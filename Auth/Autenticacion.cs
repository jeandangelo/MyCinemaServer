using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using MyCinemaServer.Data;

namespace MyCinemaServer.Auth;

// Identidad (problema C de DISENO_MULTIUSUARIO.md). Tailscale decide quién
// puede LLEGAR al servidor; esto decide quién ES una vez adentro.
//
// Dos tipos de cuenta, un solo login:
//  - admin: los perfiles de MyCinema (UserProfile). Su contraseña se verifica
//    contra la base de la app WPF con el mismo PBKDF2.
//  - invitado: cuentas creadas desde la web, en la base propia del servidor.
public static partial class Autenticacion
{
    public const string Cookie = "mc_sesion";
    public const string PoliticaLogin = "login";
    private const string ClaveUsuario = "usuario";
    private static readonly TimeSpan DuracionSesion = TimeSpan.FromDays(30);

    // Letras (con tildes y ñ), números, espacio, punto, guion y guion bajo.
    [GeneratedRegex(@"^[\p{L}\p{N}_.\- ]{3,30}$")]
    private static partial Regex NombreValido();
    private const int LargoMinimoContrasena = 6;

    // El usuario autenticado de esta petición. El middleware garantiza que
    // existe en toda ruta /api que no sea /api/auth/*.
    public static Usuario Usuario(this HttpContext ctx) => (Usuario)ctx.Items[ClaveUsuario]!;

    // Límite de intentos: PBKDF2 protege contra quien robó la base, no contra
    // quien prueba contraseñas contra el endpoint. 10 intentos por minuto y por
    // IP. Dentro del tailnet cada dispositivo tiene su IP 100.x propia.
    public static IServiceCollection AddLimiteLogin(this IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(PoliticaLogin, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "desconocida",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
        });

    // Toda ruta /api/* exige sesión, salvo /api/auth/*. Los archivos estáticos
    // (index.html, app.js) quedan públicos: son solo la pantalla de login y no
    // contienen datos. Se resuelve la sesión una vez y se deja en ctx.Items.
    // /api/stream/{id}, /api/hls/{id}/{archivo} y /api/subtitles/{id}: devuelve el id.
    private static int? RutaDeVideo(PathString ruta)
    {
        var m = RutaVideo().Match(ruta.Value ?? "");
        if (!m.Success) return null;
        var g = m.Groups[1].Success ? m.Groups[1] : m.Groups[2].Success ? m.Groups[2] : m.Groups[3];
        return int.Parse(g.Value);
    }

    [GeneratedRegex(@"^/api/(?:stream/(\d{1,9})|subtitles/(\d{1,9})|hls/(\d{1,9})/[^/]+)$")]
    private static partial Regex RutaVideoRegex();
    private static Regex RutaVideo() => RutaVideoRegex();

    public static IApplicationBuilder UseSesiones(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            var ruta = ctx.Request.Path;
            if (!ruta.StartsWithSegments("/api") || ruta.StartsWithSegments("/api/auth"))
            {
                await next();
                return;
            }

            var db = ctx.RequestServices.GetRequiredService<ServidorDb>();
            var token = ctx.Request.Cookies[Cookie];
            var usuario = string.IsNullOrEmpty(token) ? null : await db.UsuarioDeSesionAsync(token);

            // Sin cookie, el video puede traer su token propio (?k=). Solo en
            // las rutas de video y subtítulos, y solo para su película.
            if (usuario is null && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                && RutaDeVideo(ruta) is int tmdbId
                && ctx.RequestServices.GetRequiredService<TokenMedia>()
                      .Validar(ctx.Request.Query["k"], tmdbId) is int usuarioId)
                usuario = await db.UsuarioPorIdAsync(usuarioId);

            if (usuario is null)
            {
                if (RutaDeVideo(ruta) is not null)
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MyCinemaServer")
                       .LogWarning("401 en {Ruta} (sin sesión ni token válido) desde {Agente}",
                                   ruta.Value, ctx.Request.Headers.UserAgent.ToString());
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            ctx.Items[ClaveUsuario] = usuario;
            await next();
        });

    private static void PonerCookie(HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(Cookie, token, new CookieOptions
        {
            // HttpOnly: JavaScript no la puede leer, así que un XSS no la roba.
            HttpOnly = true,
            // Strict: el navegador no la manda en peticiones que nacen en otro
            // sitio. Es la defensa contra CSRF sin tokens adicionales.
            SameSite = SameSiteMode.Strict,
            // Secure=false a propósito: dentro del tailnet se usa http plano
            // (WireGuard ya cifra el tráfico). Con Secure el navegador no la
            // enviaría por http y el login nunca funcionaría.
            Secure = false,
            MaxAge = DuracionSesion,
            Path = "/",
        });

    public static void MapAuth(this WebApplication app)
    {
        var grupo = app.MapGroup("/api/auth");

        grupo.MapPost("/login", async (CredencialesDto dto, HttpContext ctx,
                                       BibliotecaDb biblioteca, ServidorDb servidor) =>
        {
            var username = dto.Username?.Trim() ?? "";
            var password = dto.Password ?? "";
            if (username.Length == 0 || password.Length == 0)
                return Results.BadRequest(new { error = "Escribe tu usuario y tu contraseña." });

            Usuario? usuario = null;

            // 1. ¿Es un perfil de MyCinema? Entonces es el dueño (admin).
            var perfil = await biblioteca.VerificarPerfilAsync(username, password);
            if (perfil is not null)
                usuario = await servidor.AsegurarAdminAsync(perfil.Id, perfil.Username ?? username);
            else
            {
                // 2. ¿Es una cuenta de invitado?
                var guardado = await servidor.BuscarUsuarioAsync(username);
                if (guardado is { Rol: ServidorDb.RolInvitado }
                    && Contrasenas.Verificar(password, guardado.Hash, guardado.Salt))
                    usuario = new Usuario(guardado.Id, guardado.Username, guardado.Rol);
                else if (guardado is null)
                    Contrasenas.GastarTiempo(password);
            }

            // Mismo mensaje para "no existe" y "contraseña incorrecta": no se
            // le dice a quien prueba cuáles nombres son reales.
            if (usuario is null)
                return Results.Json(new { error = "Usuario o contraseña incorrectos." },
                                    statusCode: StatusCodes.Status401Unauthorized);

            PonerCookie(ctx, await servidor.CrearSesionAsync(usuario.Id, DuracionSesion));
            return Results.Ok(usuario);
        }).RequireRateLimiting(PoliticaLogin);

        grupo.MapPost("/register", async (CredencialesDto dto, HttpContext ctx,
                                          BibliotecaDb biblioteca, ServidorDb servidor) =>
        {
            var username = dto.Username?.Trim() ?? "";
            var password = dto.Password ?? "";

            if (!NombreValido().IsMatch(username))
                return Results.BadRequest(new { error =
                    "El usuario debe tener entre 3 y 30 caracteres: letras, números, espacios, punto o guion." });
            if (password.Length < LargoMinimoContrasena)
                return Results.BadRequest(new { error =
                    $"La contraseña debe tener al menos {LargoMinimoContrasena} caracteres." });

            // Los nombres de los perfiles de MyCinema están reservados.
            var nuevo = await biblioteca.ExistePerfilAsync(username)
                ? null
                : await servidor.CrearInvitadoAsync(username, password);
            if (nuevo is null)
                return Results.Conflict(new { error = "Ese nombre de usuario ya existe. Prueba con otro." });

            PonerCookie(ctx, await servidor.CrearSesionAsync(nuevo.Id, DuracionSesion));
            return Results.Ok(nuevo);
        }).RequireRateLimiting(PoliticaLogin);

        grupo.MapPost("/logout", async (HttpContext ctx, ServidorDb servidor) =>
        {
            var token = ctx.Request.Cookies[Cookie];
            if (!string.IsNullOrEmpty(token)) await servidor.CerrarSesionAsync(token);
            ctx.Response.Cookies.Delete(Cookie, new CookieOptions { Path = "/" });
            return Results.NoContent();
        });

        // ¿Hay sesión? El cliente lo pregunta al cargar para decidir si muestra
        // el login o va directo a la biblioteca.
        grupo.MapGet("/me", async (HttpContext ctx, ServidorDb servidor) =>
        {
            var token = ctx.Request.Cookies[Cookie];
            var usuario = string.IsNullOrEmpty(token) ? null : await servidor.UsuarioDeSesionAsync(token);
            return usuario is null ? Results.Unauthorized() : Results.Ok(usuario);
        });
    }
}
