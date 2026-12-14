using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MyCinemaServer.Auth;
using MyCinemaServer.Biblioteca;
using MyCinemaServer.Catalogo;
using MyCinemaServer.Data;
using MyCinemaServer.Escenas;
using MyCinemaServer.Streaming;

// MyCinemaServer — el "proyeccionista" del ecosistema: sirve la biblioteca
// de MyCinema (curador WPF) al navegador del celular/TV en la red local.
// Lee el SQLite según SCHEMA_DB.md; no comparte código con la app.

var builder = WebApplication.CreateBuilder(args);
// Secretos locales (API key de TMDB). Fuera de git, opcional: sin él todo
// funciona salvo "Explorar", que avisa qué falta.
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
builder.Services.AddSingleton<BibliotecaDb>();
builder.Services.AddSingleton<ServidorDb>();
builder.Services.AddSingleton<BancoEscenas>();
builder.Services.AddSingleton<Avatares>();
builder.Services.AddSingleton<Reproducciones>();
builder.Services.AddSingleton<MyCinemaServer.Auth.TokenMedia>();
builder.Services.AddLimiteLogin();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<Tmdb>();

var app = builder.Build();
var config = app.Configuration;
var db = app.Services.GetRequiredService<BibliotecaDb>();
var servidorDb = app.Services.GetRequiredService<ServidorDb>();
var reproducciones = app.Services.GetRequiredService<Reproducciones>();
var tokenMedia = app.Services.GetRequiredService<MyCinemaServer.Auth.TokenMedia>();

// Sin la DB no hay nada que servir: error claro al arrancar, no al primer request.
if (!File.Exists(db.DbPath))
{
    app.Logger.LogCritical(
        "No existe la base de MyCinema en {Ruta}. Ajusta MyCinema:DbPath en appsettings.json.",
        db.DbPath);
    return;
}

// WAL: persiste en el archivo y permite que la app WPF y el servidor
// escriban progreso a la vez sin bloquearse (SCHEMA_DB.md → Concurrencia).
await db.ActivarWalAsync();
app.Logger.LogInformation("SQLite en WAL: {Ruta}", db.DbPath);

// Contrato v2: añade LastPlayedAt si falta (aditivo; la app WPF no se entera).
app.Logger.LogInformation("Esquema: {Resultado}", await db.AsegurarEsquemaAsync());

// Base propia: cuentas, sesiones y progreso de invitados (se crea si falta).
await servidorDb.InicializarAsync();
app.Logger.LogInformation("Base del servidor: {Ruta}", servidorDb.DbPath);
app.Logger.LogInformation("Banco de escenas: {Ruta}", app.Services.GetRequiredService<BancoEscenas>().Ruta);
if (string.IsNullOrWhiteSpace(config["Tmdb:ApiKey"]))
    app.Logger.LogWarning("Sin Tmdb:ApiKey en appsettings.local.json: \"Explorar\" no estará disponible.");

var timeoutArchivo = TimeSpan.FromSeconds(config.GetValue("MyCinema:TimeoutArchivoSegundos", 8));
var ffmpegPath = config["MyCinema:FfmpegPath"] ?? "ffmpeg";
var ffprobePath = config["MyCinema:FfprobePath"] ?? "ffprobe";
// Techo de resolución al transcodificar. Un 4K reescalado a 1080p se codifica a
// 1.47x tiempo real en una RTX 4060; sin reescalar no alcanzaría, y además
// ningún celular necesita 4K.
var anchoMaximo = config.GetValue("MyCinema:AnchoMaximoTranscode", 1920);
var hls = new Hls(ffmpegPath, app.Logger);
var subs = new Subtitulos(ffmpegPath, ffprobePath, app.Logger);

// Cliente web estático (wwwroot: index.html + app.js + styles.css).
app.UseDefaultFiles();
// no-cache = "guárdalo, pero pregúntame antes de usarlo". El navegador
// revalida con ETag (304 si no cambió, casi gratis) y nunca se queda con un
// app.js viejo tras publicar. Sin esto, al publicar llegaba el index.html
// nuevo con el app.js anterior cacheado y la página quedaba a medias.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

// Identidad: después de los estáticos (la pantalla de login es pública) y
// antes de la API (todo /api exige sesión, salvo /api/auth).
app.UseRateLimiter();
app.UseSesiones();
app.MapAuth();

// ── API mínima ───────────────────────────────────────────────────────────

// La biblioteca es la misma para todos; lo que cambia es el estado personal.
// El dueño ve el de LocalMovie (compartido con la app WPF). Un invitado ve el
// suyo, que vive en la base del servidor, y no ve las notas ni la lista del
// dueño: son datos personales de otra persona.
async Task<Func<Pelicula, Pelicula>> VistaParaAsync(Usuario u)
{
    if (u.EsAdmin) return p => p;
    var progreso = await servidorDb.GetProgresoAsync(u.Id);
    return p => progreso.TryGetValue(p.TmdbId, out var g)
        ? p with { IsWatched = g.Vista, ProgressSeconds = g.Segundos, UserRating = null, IsWatchlist = false }
        : p with { IsWatched = false, ProgressSeconds = 0, UserRating = null, IsWatchlist = false };
}

app.MapGet("/api/movies", async (HttpContext ctx) =>
{
    var vista = await VistaParaAsync(ctx.Usuario());
    return Results.Ok((await db.GetPeliculasAsync()).Select(vista));
});

app.MapGet("/api/movies/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
    await db.GetPeliculaAsync(tmdbId) is { } p
        ? Results.Ok((await VistaParaAsync(ctx.Usuario()))(p))
        : Results.NotFound());

app.MapGet("/api/continue-watching", async (HttpContext ctx) =>
{
    var u = ctx.Usuario();
    if (u.EsAdmin) return Results.Ok(await db.GetContinuarViendoAsync());

    // Mismo criterio que para el dueño: progreso pendiente (> 5 s), con
    // archivo, lo último reproducido primero.
    var progreso = await servidorDb.GetProgresoAsync(u.Id);
    var vista = await VistaParaAsync(u);
    var lista = (await db.GetPeliculasAsync())
        .Where(p => p.TieneArchivo && progreso.TryGetValue(p.TmdbId, out var g) && g.Segundos > 5)
        .OrderByDescending(p => progreso[p.TmdbId].ActualizadoEn)
        .Select(vista);
    return Results.Ok(lista);
});

// El dueño escribe en LocalMovie (frontera de escritura del contrato, sin
// cambios). Un invitado escribe en su propia tabla y no toca nada de MyCinema.
app.MapPost("/api/progress", async (ProgresoDto dto, HttpContext ctx) =>
{
    var u = ctx.Usuario();
    if (u.EsAdmin)
        return await db.GuardarProgresoAsync(dto.TmdbId, dto.Seconds, dto.Watched == true)
            ? Results.Ok()
            : Results.NotFound($"No hay película con TmdbId {dto.TmdbId}");

    if (await db.GetPeliculaAsync(dto.TmdbId) is null)
        return Results.NotFound($"No hay película con TmdbId {dto.TmdbId}");
    await servidorDb.GuardarProgresoAsync(u.Id, dto.TmdbId, dto.Seconds, dto.Watched == true);
    return Results.Ok();
});

// ── Catálogo TMDB (Explorar) ────────────────────────────────────────────
// Cualquier película, esté o no en la biblioteca. Las que sí están (con
// archivo) se marcan para que el cliente ofrezca "Reproducir".

async Task<HashSet<int>> IdsReproduciblesAsync() =>
    (await db.GetPeliculasAsync()).Where(p => p.TieneArchivo).Select(p => p.TmdbId).ToHashSet();

IResult SinTmdb() => Results.Problem(
    statusCode: (int)HttpStatusCode.ServiceUnavailable,
    title: "Catálogo no disponible",
    detail: "Falta la API key de TMDB en appsettings.local.json (Tmdb:ApiKey).");

IResult TmdbCaido() => Results.Problem(
    statusCode: (int)HttpStatusCode.BadGateway,
    title: "TMDB no respondió",
    detail: "No se pudo consultar el catálogo. Reintenta en unos segundos.");

async Task<IResult> ResponderListaAsync(Tmdb tmdb, List<ItemCatalogo>? items)
{
    if (items is null) return tmdb.Configurado ? TmdbCaido() : SinTmdb();
    var ids = await IdsReproduciblesAsync();
    return Results.Ok(items.Select(i => i with { EnBiblioteca = ids.Contains(i.TmdbId) }));
}

app.MapGet("/api/catalog/list/{tipo}", async (string tipo, int? page, Tmdb tmdb, HttpContext ctx) =>
    Tmdb.Listas.Contains(tipo)
        ? await ResponderListaAsync(tmdb, await tmdb.ListaAsync(tipo, Math.Clamp(page ?? 1, 1, 50), ctx.RequestAborted))
        : Results.NotFound());

app.MapGet("/api/catalog/search", async (string? q, int? page, int? year, Tmdb tmdb, HttpContext ctx) =>
{
    q = q?.Trim();
    if (string.IsNullOrEmpty(q) || q.Length > 100) return Results.Ok(Array.Empty<ItemCatalogo>());
    return await ResponderListaAsync(tmdb, await tmdb.BuscarAsync(q, Math.Clamp(page ?? 1, 1, 50), ctx.RequestAborted, year));
});

// ── Reseñas ─────────────────────────────────────────────────────────────
// Cada usuario tiene UNA reseña por película (nota y/o texto). Las del dueño
// viven en LocalMovie (UserRating/ReviewText, el modo Letterboxd de la app
// WPF, contrato v5); las de invitados en la base del servidor. Todas se
// muestran a todos en la ficha: es la parte social de la app.

static double? NotaValida(double? n) =>
    n is null ? null : Math.Clamp(Math.Round(n.Value * 2) / 2, 0.5, 5);

async Task<BibliotecaDb.MetadataPelicula?> MetadataDeAsync(Tmdb tmdb, int tmdbId, CancellationToken ct)
{
    var f = await tmdb.FichaAsync(tmdbId, ct);
    return f is null ? null : new BibliotecaDb.MetadataPelicula(
        f.Title, f.PosterUrl, f.Overview, f.Year,
        f.Rating?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
}

app.MapGet("/api/reviews/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
{
    var yo = ctx.Usuario();
    var lista = new List<object>();

    var dueno = await db.GetResenaDuenoAsync(tmdbId);
    if (dueno is { } d)
    {
        var cuenta = await servidorDb.DuenoAsync();
        lista.Add(new
        {
            userId = cuenta?.Id,
            username = cuenta?.Username ?? "Dueño",
            rating = d.Nota, text = d.Texto, isOwner = true, mine = yo.EsAdmin,
        });
    }

    foreach (var r in await servidorDb.GetResenasAsync(tmdbId))
        lista.Add(new
        {
            userId = (int?)r.UsuarioId, username = r.Username, rating = r.Nota, text = r.Texto,
            isOwner = false, mine = r.UsuarioId == yo.Id,
        });

    return Results.Ok(lista);
});

app.MapPut("/api/reviews/{tmdbId:int}", async (int tmdbId, ResenaDto dto, Tmdb tmdb, HttpContext ctx) =>
{
    var nota = NotaValida(dto.Rating);
    var texto = string.IsNullOrWhiteSpace(dto.Text) ? null : dto.Text.Trim();
    if (texto is { Length: > 4000 }) return Results.BadRequest(new { error = "La reseña es muy larga (máximo 4000 caracteres)." });
    if (nota is null && texto is null) return Results.BadRequest(new { error = "Pon una nota o escribe algo." });

    var u = ctx.Usuario();
    if (u.EsAdmin)
    {
        // Puede que la película no esté en LocalMovie (una de Explorar): se
        // crea con su metadata de TMDB, sin archivo, como hace la app WPF.
        var meta = await MetadataDeAsync(tmdb, tmdbId, ctx.RequestAborted);
        if (meta is null) return tmdb.Configurado ? Results.NotFound() : SinTmdb();
        await db.GuardarResenaDuenoAsync(tmdbId, nota, texto, meta);
    }
    else
    {
        await servidorDb.GuardarResenaAsync(u.Id, tmdbId, nota, texto);
    }
    return Results.NoContent();
});

app.MapDelete("/api/reviews/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
{
    var u = ctx.Usuario();
    if (u.EsAdmin) await db.BorrarResenaDuenoAsync(tmdbId);
    else await servidorDb.BorrarResenaAsync(u.Id, tmdbId);
    return Results.NoContent();
});

// ── Pedidos ─────────────────────────────────────────────────────────────
// Un invitado pide una película que no está; el admin la ve en "Agregar" y,
// al vincular su archivo, el pedido se marca como cumplido solo.

static object PedidoJson(ServidorDb.PedidoGuardado p) => new
{
    id = p.Id, username = p.Username, tmdbId = p.TmdbId, title = p.Titulo, year = p.Anio,
    posterUrl = p.PosterUrl, note = p.Nota, status = p.Estado,
    createdAt = new DateTime(p.CreadoEn).ToString("yyyy-MM-dd"),
};

app.MapGet("/api/requests/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
    await servidorDb.GetMiPedidoAsync(ctx.Usuario().Id, tmdbId) is { } p
        ? Results.Ok(PedidoJson(p))
        : Results.NoContent());

// Cuerpo con llaves y return a propósito: una lambda async de UNA expresión
// que solo recibe HttpContext encaja como RequestDelegate, y ASP.NET descarta
// el resultado (responde 200 vacío). Pasó aquí.
app.MapGet("/api/requests", async (HttpContext ctx) =>
{
    var lista = await servidorDb.GetPedidosAsync(ctx.Usuario().Id);
    return Results.Ok(lista.Select(PedidoJson));
});

app.MapPost("/api/requests", async (PedidoDto dto, Tmdb tmdb, HttpContext ctx) =>
{
    var u = ctx.Usuario();
    if (u.EsAdmin) return Results.BadRequest(new { error = "El admin agrega la película directamente desde Agregar." });

    var local = await db.GetPeliculaAsync(dto.TmdbId);
    if (local?.TieneArchivo == true) return Results.Conflict(new { error = "Esa película ya está en la biblioteca." });

    var f = await tmdb.FichaAsync(dto.TmdbId, ctx.RequestAborted);
    if (f is null) return tmdb.Configurado ? Results.NotFound() : SinTmdb();

    var nota = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim();
    if (nota is { Length: > 500 }) nota = nota[..500];
    await servidorDb.CrearPedidoAsync(u.Id, dto.TmdbId, f.Title, f.Year, f.PosterUrl, nota);
    return Results.Ok(PedidoJson((await servidorDb.GetMiPedidoAsync(u.Id, dto.TmdbId))!));
});

app.MapDelete("/api/requests/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
    await servidorDb.CancelarPedidoAsync(ctx.Usuario().Id, tmdbId) ? Results.NoContent() : Results.NotFound());

// ── Administración: agregar películas a la biblioteca (solo admin) ──────
// Equivalente web de "vincular archivo" en MovieDetail de la app WPF: se
// elige un video de la carpeta de películas y la película de TMDB que es.
// Escribe en LocalMovie → contrato v4 (SCHEMA_DB.md).

var peliculasRoot = Environment.ExpandEnvironmentVariables(
    (config["MyCinema:PeliculasRoot"] ?? "X:/Peliculas").Replace('/', Path.DirectorySeparatorChar));
var timeoutEscaneo = TimeSpan.FromSeconds(config.GetValue("MyCinema:TimeoutEscaneoSegundos", 30));

var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (ctx, next) =>
    ctx.HttpContext.Usuario().EsAdmin
        ? await next(ctx)
        : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Solo el administrador puede hacer esto."));

IResult UnidadNoResponde(string detalle) => Results.Problem(
    statusCode: (int)HttpStatusCode.ServiceUnavailable,
    title: "La carpeta de películas no responde",
    detail: detalle);

// Todos los videos de la carpeta, con su vínculo actual (si tienen) y una
// sugerencia de búsqueda sacada del nombre del archivo.
admin.MapGet("/files", async () =>
{
    var escaneo = await ArchivosLocales.EscanearAsync(peliculasRoot, timeoutEscaneo, app.Logger);
    if (escaneo.Error is not null)
    {
        app.Logger.LogWarning("Agregar: {Error}", escaneo.Error);
        return UnidadNoResponde(escaneo.Error);
    }

    var vinculos = await db.GetVinculosAsync();
    var lista = escaneo.Archivos.Select(a =>
    {
        var (texto, anio) = ArchivosLocales.Sugerencia(a.Nombre);
        var vinculo = vinculos.TryGetValue(Path.GetFullPath(a.RutaCompleta), out var v) ? v : default;
        return new
        {
            path = a.RutaRelativa,
            name = a.Nombre,
            bytes = a.Bytes,
            linkedTmdbId = vinculo.TmdbId == 0 ? (int?)null : vinculo.TmdbId,
            linkedTitle = vinculo.Title,
            suggestion = texto,
            suggestionYear = anio,
        };
    });
    return Results.Ok(new { files = lista, skippedFolders = escaneo.CarpetasConError });
});

admin.MapPost("/link", async (VincularDto dto, Tmdb tmdb, HttpContext ctx) =>
{
    var ruta = ArchivosLocales.Resolver(peliculasRoot, dto.Path);
    if (ruta is null) return Results.BadRequest(new { error = "Ruta de archivo inválida." });
    if (!await Video.AccesibleAsync(ruta, timeoutArchivo))
        return Results.NotFound(new { error = "El archivo no existe o la unidad no responde." });

    // Un archivo, una película: si ya está vinculado a OTRA, se avisa en vez
    // de dejar dos películas apuntando al mismo video.
    var vinculos = await db.GetVinculosAsync();
    if (vinculos.TryGetValue(Path.GetFullPath(ruta), out var actual) && actual.TmdbId != dto.TmdbId)
        return Results.Conflict(new { error = $"Ese archivo ya está vinculado a \"{actual.Title}\". Desvincúlalo primero." });

    // La metadata sale de TMDB en el servidor, no del cliente: así lo que se
    // guarda en la base de MyCinema es siempre dato de TMDB, no texto libre.
    var ficha = await tmdb.FichaAsync(dto.TmdbId, ctx.RequestAborted);
    if (ficha is null) return tmdb.Configurado ? Results.NotFound(new { error = "TMDB no encontró esa película." }) : SinTmdb();

    var meta = new BibliotecaDb.MetadataPelicula(
        ficha.Title, ficha.PosterUrl, ficha.Overview, ficha.Year,
        ficha.Rating?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
    await db.VincularAsync(dto.TmdbId, ruta, meta);
    var cumplidos = await servidorDb.CumplirPedidosAsync(dto.TmdbId);
    if (cumplidos > 0)
        app.Logger.LogInformation("Pedidos cumplidos al vincular {Id}: {N}", dto.TmdbId, cumplidos);
    app.Logger.LogInformation("{Usuario} vinculó {Archivo} → {Titulo} ({Id})",
        ctx.Usuario().Username, dto.Path, ficha.Title, dto.TmdbId);
    return Results.Ok(new { tmdbId = dto.TmdbId, title = ficha.Title });
});

// Pedidos de todos los invitados: pendientes primero, y los resueltos del
// último mes para tener contexto.
admin.MapGet("/requests", async () =>
    Results.Ok((await servidorDb.GetPedidosAsync()).Select(PedidoJson)));

admin.MapPost("/requests/{id:int}/reject", async (int id) =>
    await servidorDb.RechazarPedidoAsync(id) ? Results.NoContent() : Results.NotFound());

admin.MapPost("/unlink/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
{
    if (!await db.DesvincularAsync(tmdbId)) return Results.NotFound();
    app.Logger.LogInformation("{Usuario} desvinculó la película {Id}", ctx.Usuario().Username, tmdbId);
    return Results.NoContent();
});

// Cortar escenas desde el reproductor web: lo mismo que [I]/[O] en el player
// WPF. Solo guarda el corte (sin tags); se etiqueta después en el Etiquetador
// de la app. Escribe en el banco de escenas de CineReel, no en el SQLite:
// ver "Banco de escenas" en SCHEMA_DB.md. Solo admin: el banco es de Jean.
admin.MapPost("/scenes", async (EscenaDto dto, BancoEscenas banco, Tmdb tmdb, HttpContext ctx) =>
{
    if (dto.In < 0 || dto.Out <= dto.In)
        return Results.BadRequest(new { error = "El final del corte debe ser posterior al inicio." });

    var peli = await db.GetPeliculaAsync(dto.TmdbId);
    if (peli is null) return Results.NotFound(new { error = "Esa película no está en la biblioteca." });

    // Igual que el player WPF: director desde TMDB (si no hay key o TMDB no
    // responde, la escena se guarda igual, sin director).
    var ficha = await tmdb.FichaAsync(dto.TmdbId, ctx.RequestAborted);
    var datos = new BancoEscenas.DatosPelicula(
        peli.TmdbId, peli.Title, ficha?.Directors.FirstOrDefault(),
        int.TryParse(peli.Year, out var anio) ? anio : 0,
        await db.GetRutaArchivoAsync(dto.TmdbId), peli.UserRating);

    try
    {
        var escena = await banco.AgregarAsync(datos,
            TimeSpan.FromSeconds(Math.Round(dto.In, 3)), TimeSpan.FromSeconds(Math.Round(dto.Out, 3)));
        app.Logger.LogInformation("{Usuario} cortó la escena {Id} ({In} → {Out})",
            ctx.Usuario().Username, escena.Id, escena.In, escena.Out);
        return Results.Ok(new { id = escena.Id, @in = escena.In, @out = escena.Out });
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
    {
        app.Logger.LogWarning(e, "No se pudo guardar la escena en {Ruta}", banco.Ruta);
        return Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
            title: "No se pudo guardar la escena", detail: e.Message);
    }
});

app.MapGet("/api/catalog/movie/{tmdbId:int}", async (int tmdbId, Tmdb tmdb, HttpContext ctx) =>
{
    var ficha = await tmdb.FichaAsync(tmdbId, ctx.RequestAborted);
    if (ficha is null)
        return !tmdb.Configurado ? SinTmdb() : Results.NotFound();

    var local = await db.GetPeliculaAsync(tmdbId);
    var ids = await IdsReproduciblesAsync();
    return Results.Ok(ficha with
    {
        EnBiblioteca = local is not null,
        TieneArchivo = local?.TieneArchivo == true,
        Recommendations = ficha.Recommendations
            .Select(i => i with { EnBiblioteca = ids.Contains(i.TmdbId) }).ToList(),
    });
});

// ── Película en uso: una persona a la vez ────────────────────────────────
// El reproductor llama a /start al abrir y cada 15 s (latido). Si otra persona
// la está viendo responde 409 con su nombre e id (para mostrar su foto).

IResult EnUso(Reproducciones.Ocupante o) => Results.Json(
    new { error = $"{o.Username} está viendo esta película.", username = o.Username, userId = o.UsuarioId },
    statusCode: StatusCodes.Status409Conflict);

// Diagnóstico del reproductor: el cliente cuenta qué sabe reproducir el
// aparato y qué error dio el video. Sirve para aparatos que no tienen
// consola de desarrollador a mano (PS4, teles). Solo se registra en el log.
app.MapPost("/api/diag", async (HttpContext ctx) =>
{
    using var lector = new StreamReader(ctx.Request.Body);
    var texto = await lector.ReadToEndAsync();
    if (texto.Length > 2000) texto = texto[..2000];
    app.Logger.LogInformation("Diagnóstico de {Usuario}: {Texto} | {Agente}",
        ctx.Usuario().Username, texto, ctx.Request.Headers.UserAgent.ToString());
    return Results.NoContent();
});

app.MapPost("/api/playback/{tmdbId:int}/start", (int tmdbId, HttpContext ctx) =>
{
    var u = ctx.Usuario();
    // El token "k" es para el <video>: hay navegadores (PS4) que piden el
    // video sin cookie. Ver Auth/TokenMedia.cs.
    return reproducciones.Tomar(tmdbId, u.Id, u.Username) is { } otro
        ? EnUso(otro)
        : Results.Ok(new { k = tokenMedia.Emitir(u.Id, tmdbId) });
});

// POST y no DELETE: al cerrar la pestaña se manda con sendBeacon, que solo hace POST.
app.MapPost("/api/playback/{tmdbId:int}/stop", (int tmdbId, HttpContext ctx) =>
{
    reproducciones.Soltar(tmdbId, ctx.Usuario().Id);
    return Results.NoContent();
});

// ── Fotos de perfil ─────────────────────────────────────────────────────

// Cuerpo = la imagen tal cual (no multipart): el cliente manda el File con su
// tipo. Se limita el tamaño ANTES de leer todo y se valida por contenido.
app.MapPost("/api/me/avatar", async (HttpContext ctx, Avatares avatares) =>
{
    if (ctx.Request.ContentLength is > Avatares.TamanoMaximo)
        return Results.BadRequest(new { error = "La foto pesa más de 3 MB." });

    using var ms = new MemoryStream();
    var buffer = new byte[81920];
    int leidos;
    while ((leidos = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
    {
        if (ms.Length + leidos > Avatares.TamanoMaximo)
            return Results.BadRequest(new { error = "La foto pesa más de 3 MB." });
        ms.Write(buffer, 0, leidos);
    }

    var datos = ms.ToArray();
    var ext = Avatares.TipoReal(datos);
    if (ext is null) return Results.BadRequest(new { error = "Solo fotos JPG, PNG o WebP." });

    await avatares.GuardarAsync(ctx.Usuario().Id, datos, ext);
    return Results.NoContent();
});

app.MapDelete("/api/me/avatar", (HttpContext ctx, Avatares avatares) =>
{
    avatares.Borrar(ctx.Usuario().Id);
    return Results.NoContent();
});

// Cualquiera con sesión puede ver la foto de cualquiera (aparece en reseñas,
// pedidos y en el aviso de película en uso). 404 = sin foto: el cliente pone
// la inicial del nombre.
app.MapGet("/api/users/{id:int}/avatar", async (int id, Avatares avatares) =>
{
    var propia = avatares.RutaDe(id);
    if (propia is not null) return Results.File(propia, Avatares.ContentType(propia));

    // Dueño sin foto subida desde la web: la de la app de escritorio, si
    // existe y es una imagen de verdad.
    if (await servidorDb.PerfilIdDeAsync(id) is { } perfilId
        && await db.GetAvatarPerfilAsync(perfilId) is { Length: > 0 } ruta
        && File.Exists(ruta))
    {
        var cabecera = new byte[12];
        await using (var f = File.OpenRead(ruta)) await f.ReadAsync(cabecera);
        if (Avatares.TipoReal(cabecera) is { } ext)
            return Results.File(ruta, Avatares.ContentType("x" + ext));
    }
    return Results.NotFound();
});

// Streaming. `t` = segundo inicial (solo tiene efecto en remux; el MP4
// directo hace seek con range requests del propio navegador).
app.MapGet("/api/stream/{tmdbId:int}", async (int tmdbId, double? t, HttpContext ctx) =>
{
    // El bloqueo también se aplica aquí, no solo en el cliente: quien se
    // salte la pantalla de aviso igual recibe 409.
    if (reproducciones.OcupadaPorOtro(tmdbId, ctx.Usuario().Id) is { } otro) return EnUso(otro);
    var ruta = await db.GetRutaArchivoAsync(tmdbId);
    if (ruta is null)
        return Results.NotFound("Esta película no tiene archivo vinculado.");

    // La unidad rclone (X:) puede colgarse igual que le pasaba a VLC:
    // chequeo con timeout y 503 claro, nunca un request colgado.
    if (!await Video.AccesibleAsync(ruta, timeoutArchivo))
        return Results.Problem(
            statusCode: (int)HttpStatusCode.ServiceUnavailable,
            title: "La unidad de películas no responde",
            detail: "El montaje rclone (X:) no está sirviendo datos. " +
                    "Espera unos segundos y reintenta, o reinicia el montaje.");

    // La estrategia sale de los códecs reales (ffprobe, cacheado), no de la
    // extensión: un .mkv puede traer h264 compatible o HEVC que el navegador
    // no decodifica.
    var info = await Video.AnalizarAsync(ffprobePath, ruta, app.Logger, ctx.RequestAborted);
    var estrategia = Video.Decidir(ruta, info);

    // Rastro para diagnosticar aparatos nuevos (PS4, teles): solo el primer
    // pedido de cada reproducción, no cada trozo de rango.
    var rango = ctx.Request.Headers.Range.ToString();
    if (string.IsNullOrEmpty(rango) || rango.StartsWith("bytes=0-"))
        app.Logger.LogInformation("Stream {Id} → {Estrategia} ({Video}/{Audio} {Ancho}x{Alto}) para {Usuario} desde {Agente}",
            tmdbId, estrategia, info?.VideoCodec, info?.AudioCodec, info?.Ancho, info?.Alto,
            ctx.Usuario().Username, ctx.Request.Headers.UserAgent.ToString());

    // Solo la vía directa conserva el seek libre del navegador (range requests).
    // Todo lo que pasa por ffmpeg se genera al vuelo y únicamente admite
    // reanudar desde un punto con ?t=segundos.
    if (estrategia == Video.Estrategia.Directo)
        return Results.File(ruta, Video.ContentTypeDirecto(ruta), enableRangeProcessing: true);

    return Results.Stream(
        salida => Video.ServirAsync(ffmpegPath, ruta, estrategia, info, t ?? 0,
                                    anchoMaximo, salida, ctx.RequestAborted, app.Logger),
        contentType: "video/mp4");
});

// Subtítulos en WebVTT. Los navegadores NO entienden .srt: el <track> del
// elemento <video> solo acepta WebVTT, así que aunque el .srt esté junto a la
// película hay que convertirlo y servirlo. Devuelve 404 si no hay ninguno
// utilizable; el cliente lo trata como "esta película no tiene subtítulos".
app.MapGet("/api/subtitles/{tmdbId:int}", async (int tmdbId, HttpContext ctx) =>
{
    var ruta = await db.GetRutaArchivoAsync(tmdbId);
    if (ruta is null) return Results.NotFound();

    var vtt = await subs.ObtenerVttAsync(ruta, ctx.RequestAborted);
    return vtt is not null
        ? Results.File(vtt, "text/vtt; charset=utf-8")
        : Results.NotFound();
});

// Cerrar la sesión HLS al salir del reproductor. Sin esto ffmpeg sigue
// transcodificando una película que ya nadie mira: ocupa disco y compite por la
// unidad rclone con la siguiente que se abra. El cliente lo llama con
// keepalive para que sobreviva a la navegación.
app.MapDelete("/api/hls/{tmdbId:int}", (int tmdbId, HttpContext ctx) =>
{
    // Solo quien la está viendo puede cerrar la conversión: si no, alguien
    // bloqueado podría cortarle la película al otro.
    if (reproducciones.OcupadaPorOtro(tmdbId, ctx.Usuario().Id) is not null) return Results.NoContent();
    hls.Cerrar(tmdbId);
    return Results.NoContent();
});

// ── HLS ──────────────────────────────────────────────────────────────────
// La vía que funciona en iOS. El pipe de arriba se conserva para clientes que
// lo prefieran (Chrome de escritorio lo reproduce sin problema), pero este es
// el camino por defecto para todo lo que no se sirve como archivo directo.
app.MapGet("/api/hls/{tmdbId:int}/{archivo}", async (int tmdbId, string archivo, double? t, HttpContext ctx) =>
{
    // Path traversal: el nombre viene del cliente y se usa para abrir un
    // archivo. Se valida contra el formato exacto que genera ffmpeg.
    if (!Hls.NombreValido(archivo)) return Results.BadRequest("nombre de segmento inválido");

    if (archivo == "playlist.m3u8" && reproducciones.OcupadaPorOtro(tmdbId, ctx.Usuario().Id) is { } otro)
        return EnUso(otro);

    var carpeta = hls.CarpetaDe(tmdbId);

    // Los segmentos ya existen en disco: se sirven como archivo estático, con
    // rangos y longitud conocida. Eso es justamente lo que le faltaba al pipe.
    if (archivo != "playlist.m3u8")
    {
        var seg = Path.Combine(carpeta, archivo);
        return File.Exists(seg)
            ? Results.File(seg, Hls.ContentType(archivo), enableRangeProcessing: true)
            : Results.NotFound();
    }

    // Camino rápido: el reproductor repide la lista cada pocos segundos para
    // ver los segmentos nuevos. Con la sesión ya viva no hay nada que
    // comprobar, y repetir aquí el chequeo del montaje competía con el propio
    // ffmpeg por la unidad rclone hasta agotar su timeout y cortar la
    // reproducción con un 503.
    var listaActiva = hls.ListaSiActiva(tmdbId, t ?? 0);
    if (listaActiva is not null)
        return Results.Bytes(Hls.ConToken(await Hls.LeerListaAsync(listaActiva, ctx.RequestAborted), ctx.Request.Query["k"]),
                             Hls.ContentType(archivo));

    var ruta = await db.GetRutaArchivoAsync(tmdbId);
    if (ruta is null) return Results.NotFound("Esta película no tiene archivo vinculado.");

    // NO se comprueba aquí que el montaje responda, a diferencia de la ruta de
    // archivo directo. Ese chequeo cuesta hasta TimeoutArchivoSegundos en serie
    // antes de intentar nada, y sobre un montaje rclone dormido se agotaba y
    // devolvía 503 en el primer intento de una película "fría" — el usuario
    // salía, volvía a entrar, y entonces sí funcionaba porque el montaje ya
    // estaba despierto.
    //
    // Es trabajo duplicado: ffmpeg va a abrir el archivo igualmente y al
    // hacerlo despierta el montaje él solo. Si de verdad no responde, no habrá
    // segmentos y PrepararAsync devuelve null, que es donde se informa el error.
    var info = await Video.AnalizarAsync(ffprobePath, ruta, app.Logger, ctx.RequestAborted);
    var estrategia = Video.Decidir(ruta, info);

    var lista = await hls.PrepararAsync(tmdbId, ruta, estrategia, info, t ?? 0,
                                        anchoMaximo, ctx.RequestAborted);
    if (lista is null)
        return Results.Problem(
            statusCode: (int)HttpStatusCode.ServiceUnavailable,
            title: "No se pudo preparar la película",
            detail: "La unidad de películas puede estar despertando. Reintenta en unos segundos.");

    // Copia en memoria, no Results.File: la lista sigue creciendo mientras
    // ffmpeg trabaja y declarar su tamaño produce un Content-Length mismatch.
    var bytes = Hls.ConToken(await Hls.LeerListaAsync(lista, ctx.RequestAborted), ctx.Request.Query["k"]);
    return Results.Bytes(bytes, Hls.ContentType(archivo));
});

// URL útil en consola: el celular entra por la IP de red local.
// Solo se anuncian IPs de LAN REAL (interfaz activa con puerta de enlace).
// Antes se listaban todas las IPv4 de la máquina, incluidas las de adaptadores
// virtuales (VirtualBox host-only, Hyper-V/WSL Default Switch): esas rutas el
// celular no las alcanza y elegir una dejaba la página en blanco.
var puerto = new Uri((config["urls"] ?? "http://0.0.0.0:5089").Replace("0.0.0.0", "127.0.0.1")).Port;
var ipsLan = NetworkInterface.GetAllNetworkInterfaces()
    .Where(ni => ni.OperationalStatus == OperationalStatus.Up
        && ni.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
    // Con puerta de enlace IPv4 => es la red por la que sales a internet / LAN;
    // los adaptadores virtuales no tienen gateway y quedan fuera.
    .Where(ni => ni.GetIPProperties().GatewayAddresses
        .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
            && !g.Address.Equals(IPAddress.Any)))
    .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
    .Select(u => u.Address)
    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
    .ToList();

// Tailscale: direcciones del rango CGNAT 100.64.0.0/10, que es el espacio que
// usa para su red privada. Se detectan por rango y no por nombre de interfaz
// porque el filtro de "puerta de enlace" de arriba las descarta: un túnel no
// tiene gateway. Estas son las URLs que funcionan DESDE FUERA de la casa.
var ipsTailscale = NetworkInterface.GetAllNetworkInterfaces()
    .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
    .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
    .Select(u => u.Address)
    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && EsRangoTailscale(a))
    .ToList();

// 100.64.0.0/10 = los primeros 10 bits fijos: 100.64.x.x a 100.127.x.x
static bool EsRangoTailscale(IPAddress ip)
{
    var b = ip.GetAddressBytes();
    return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
}

// URL recomendada: el nombre .local (mDNS/Bonjour) NO cambia aunque el router
// reasigne la IP por DHCP. Es la que conviene guardar en el celular.
app.Logger.LogInformation("URL estable en la LAN: http://{Host}.local:{Puerto}",
    Environment.MachineName.ToLowerInvariant(), puerto);

foreach (var ip in ipsTailscale)
    app.Logger.LogInformation("URL por Tailscale (funciona fuera de casa): http://{Ip}:{Puerto}", ip, puerto);

if (ipsTailscale.Count == 0)
    app.Logger.LogInformation("Tailscale no detectado: solo habrá acceso desde la red local.");

if (ipsLan.Count == 0)
    app.Logger.LogWarning("No se detectó una IP de LAN con puerta de enlace; " +
        "revisa que estés conectado a la Wi-Fi antes de abrir desde el celular.");
foreach (var ip in ipsLan)
    app.Logger.LogInformation("Alternativa por IP (puede cambiar): http://{Ip}:{Puerto}", ip, puerto);

app.Run();
