using System.Net;
using System.Net.Sockets;
using MyCinemaServer.Data;
using MyCinemaServer.Streaming;

// MyCinemaServer — el "proyeccionista" del ecosistema: sirve la biblioteca
// de MyCinema (curador WPF) al navegador del celular/TV en la red local.
// Lee el SQLite según SCHEMA_DB.md; no comparte código con la app.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<BibliotecaDb>();

var app = builder.Build();
var config = app.Configuration;
var db = app.Services.GetRequiredService<BibliotecaDb>();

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

var timeoutArchivo = TimeSpan.FromSeconds(config.GetValue("MyCinema:TimeoutArchivoSegundos", 8));
var ffmpegPath = config["MyCinema:FfmpegPath"] ?? "ffmpeg";

// Cliente web estático (wwwroot: index.html + app.js + styles.css).
app.UseDefaultFiles();
app.UseStaticFiles();

// ── API mínima ───────────────────────────────────────────────────────────

app.MapGet("/api/movies", async () =>
    Results.Ok(await db.GetPeliculasAsync()));

app.MapGet("/api/movies/{tmdbId:int}", async (int tmdbId) =>
    await db.GetPeliculaAsync(tmdbId) is { } p ? Results.Ok(p) : Results.NotFound());

app.MapGet("/api/continue-watching", async () =>
    Results.Ok(await db.GetContinuarViendoAsync()));

app.MapGet("/api/profiles", async () =>
    Results.Ok(await db.GetPerfilesAsync()));

app.MapPost("/api/progress", async (ProgresoDto dto) =>
    await db.GuardarProgresoAsync(dto.TmdbId, dto.Seconds, dto.Watched == true)
        ? Results.Ok()
        : Results.NotFound($"No hay película con TmdbId {dto.TmdbId}"));

// Streaming. `t` = segundo inicial (solo tiene efecto en remux; el MP4
// directo hace seek con range requests del propio navegador).
app.MapGet("/api/stream/{tmdbId:int}", async (int tmdbId, double? t, HttpContext ctx) =>
{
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

    if (!Video.RequiereRemux(ruta))
        return Results.File(ruta, Video.ContentTypeDirecto(ruta), enableRangeProcessing: true);

    // MKV → MP4 fragmentado al vuelo (sin recompresión).
    return Results.Stream(
        salida => Video.RemuxAsync(ffmpegPath, ruta, t ?? 0, salida, ctx.RequestAborted, app.Logger),
        contentType: "video/mp4");
});

// URLs útiles en consola: el celular entra por la IP de red local.
foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName())
             .Where(a => a.AddressFamily == AddressFamily.InterNetwork))
{
    var puerto = new Uri((config["urls"] ?? "http://0.0.0.0:5089").Replace("0.0.0.0", "127.0.0.1")).Port;
    app.Logger.LogInformation("Acceso en red local: http://{Ip}:{Puerto}", ip, puerto);
}

app.Run();
