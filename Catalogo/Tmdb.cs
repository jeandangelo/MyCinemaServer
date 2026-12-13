using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;

namespace MyCinemaServer.Catalogo;

// Catálogo TMDB para la web: explorar y buscar CUALQUIER película, no solo las
// de la biblioteca. El servidor hace de intermediario (proxy):
//  - La API key vive solo aquí (appsettings.local.json, fuera de git) y nunca
//    llega al navegador. Si el cliente llamara a TMDB directo, la key estaría
//    en app.js a la vista de cualquier invitado.
//  - Se devuelven modelos slim: el cliente no depende del formato de TMDB.
//  - Caché en memoria: los populares no cambian cada minuto, y así diez
//    invitados mirando "Explorar" no son diez llamadas a TMDB.
// Las imágenes (pósters, fondos) sí las carga el navegador directo desde
// image.tmdb.org: son públicas y no llevan la key.
public sealed class Tmdb
{
    private readonly string _baseUrl;
    private const string Idioma = "es-ES";
    private const string Imagenes = "https://image.tmdb.org/t/p/";

    // Listas que se pueden pedir. Lista blanca: el tipo viene del cliente y
    // se usa para armar la URL, así que no se acepta cualquier texto.
    public static readonly IReadOnlySet<string> Listas =
        new HashSet<string> { "popular", "top_rated", "now_playing", "upcoming" };

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<Tmdb> _log;
    private readonly string? _apiKey;

    public bool Configurado => !string.IsNullOrWhiteSpace(_apiKey);

    public Tmdb(HttpClient http, IMemoryCache cache, IConfiguration config, ILogger<Tmdb> log)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(10);
        _cache = cache;
        _log = log;
        _apiKey = config["Tmdb:ApiKey"];
        // Configurable solo para pruebas (un TMDB falso local); en uso real no se toca.
        _baseUrl = config["Tmdb:BaseUrl"] ?? "https://api.themoviedb.org/3";
    }

    public Task<List<ItemCatalogo>?> ListaAsync(string tipo, int pagina, CancellationToken ct) =>
        ConCacheAsync($"lista:{tipo}:{pagina}", TimeSpan.FromHours(1), async () =>
        {
            var r = await GetAsync<RespuestaPaginada>($"/movie/{tipo}?language={Idioma}&region=CL&page={pagina}", ct);
            return r?.Results.Select(ItemDe).ToList();
        });

    // anio (opcional) acota la búsqueda: "Oldboy" + 2003 no confunde con el remake.
    public Task<List<ItemCatalogo>?> BuscarAsync(string texto, int pagina, CancellationToken ct, int? anio = null) =>
        ConCacheAsync($"buscar:{texto.ToLowerInvariant()}:{pagina}:{anio}", TimeSpan.FromMinutes(15), async () =>
        {
            var q = Uri.EscapeDataString(texto);
            var filtroAnio = anio is >= 1888 and <= 2100 ? $"&year={anio}" : "";
            var r = await GetAsync<RespuestaPaginada>($"/search/movie?language={Idioma}&query={q}&page={pagina}&include_adult=false{filtroAnio}", ct);
            return r?.Results.Select(ItemDe).ToList();
        });

    public Task<FichaCatalogo?> FichaAsync(int tmdbId, CancellationToken ct) =>
        ConCacheAsync($"ficha:{tmdbId}", TimeSpan.FromHours(6), async () =>
        {
            // append_to_response: créditos, videos y recomendaciones en UNA
            // llamada en vez de cuatro.
            var d = await GetAsync<DetalleTmdb>(
                $"/movie/{tmdbId}?language={Idioma}&append_to_response=credits,videos,recommendations" +
                "&include_video_language=es,en", ct);
            if (d is null) return null;

            var trailer = d.Videos?.Results
                .Where(v => v.Site == "YouTube" && v.Type == "Trailer")
                .OrderByDescending(v => v.Iso639 == "es")
                .Select(v => v.Key)
                .FirstOrDefault();

            return new FichaCatalogo(
                TmdbId: d.Id,
                Title: d.Title ?? d.OriginalTitle ?? "",
                OriginalTitle: d.OriginalTitle,
                Year: Anio(d.ReleaseDate),
                PosterUrl: Imagen("w500", d.PosterPath),
                BackdropUrl: Imagen("w1280", d.BackdropPath),
                Overview: string.IsNullOrWhiteSpace(d.Overview) ? null : d.Overview,
                Tagline: string.IsNullOrWhiteSpace(d.Tagline) ? null : d.Tagline,
                Runtime: d.Runtime is > 0 ? d.Runtime : null,
                Rating: d.VoteAverage is > 0 ? Math.Round(d.VoteAverage.Value, 1) : null,
                Genres: d.Genres?.Select(g => g.Name).ToList() ?? [],
                Directors: d.Credits?.Crew.Where(c => c.Job == "Director").Select(c => c.Name).Distinct().ToList() ?? [],
                Cast: d.Credits?.Cast.OrderBy(c => c.Order).Take(10)
                    .Select(c => new Persona(c.Name, c.Character, Imagen("w185", c.ProfilePath))).ToList() ?? [],
                TrailerYoutubeKey: trailer,
                Recommendations: d.Recommendations?.Results.Take(12).Select(ItemDe).ToList() ?? [],
                EnBiblioteca: false,
                TieneArchivo: false);
        });

    // ── Infraestructura ─────────────────────────────────────────────────

    // Solo se cachean los aciertos: un fallo de red no debe quedar pegado
    // una hora. GetOrCreateAsync cachearía también el null.
    private async Task<T?> ConCacheAsync<T>(string clave, TimeSpan duracion, Func<Task<T?>> obtener) where T : class
    {
        if (_cache.TryGetValue(clave, out T? guardado)) return guardado;
        var valor = await obtener();
        if (valor is not null) _cache.Set(clave, valor, duracion);
        return valor;
    }

    // null = TMDB no respondió o el recurso no existe. Un reintento: esta
    // máquina sufre corrupción TLS intermitente (ver CLAUDE.md) y una
    // respuesta pequeña casi siempre pasa al segundo intento.
    private async Task<T?> GetAsync<T>(string ruta, CancellationToken ct) where T : class
    {
        if (!Configurado) return null;
        var url = $"{_baseUrl}{ruta}&api_key={_apiKey}";
        for (int intento = 1; intento <= 2; intento++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (resp.StatusCode == HttpStatusCode.NotFound) return null;
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    _log.LogError("TMDB rechazó la API key (401). Revisa Tmdb:ApiKey en appsettings.local.json.");
                    return null;
                }
                resp.EnsureSuccessStatusCode();
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                return await JsonSerializer.DeserializeAsync<T>(s, cancellationToken: ct);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or JsonException
                                      && !ct.IsCancellationRequested)
            {
                // Nunca se loguea la URL: lleva la key. Por lo mismo appsettings.json
        // baja System.Net.Http.HttpClient a Warning: su log Information
        // imprime la URL completa de cada petición, key incluida.
                _log.LogWarning("TMDB falló (intento {Intento}) en {Ruta}: {Error}",
                    intento, ruta.Split('?')[0], e.Message);
            }
        }
        return null;
    }

    private static string? Imagen(string tamano, string? ruta) =>
        string.IsNullOrEmpty(ruta) ? null : Imagenes + tamano + ruta;

    private static string? Anio(string? fecha) =>
        fecha is { Length: >= 4 } ? fecha[..4] : null;

    private static ItemCatalogo ItemDe(ResultadoTmdb r) => new(
        r.Id, r.Title ?? r.OriginalTitle ?? "", Anio(r.ReleaseDate),
        Imagen("w342", r.PosterPath),
        r.VoteAverage is > 0 ? Math.Round(r.VoteAverage.Value, 1) : null,
        false);

    // ── Formato de TMDB (solo lo que se usa) ────────────────────────────

    private sealed record RespuestaPaginada([property: JsonPropertyName("results")] List<ResultadoTmdb> Results);

    private sealed record ResultadoTmdb(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("original_title")] string? OriginalTitle,
        [property: JsonPropertyName("release_date")] string? ReleaseDate,
        [property: JsonPropertyName("poster_path")] string? PosterPath,
        [property: JsonPropertyName("vote_average")] double? VoteAverage);

    private sealed record DetalleTmdb(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("original_title")] string? OriginalTitle,
        [property: JsonPropertyName("release_date")] string? ReleaseDate,
        [property: JsonPropertyName("poster_path")] string? PosterPath,
        [property: JsonPropertyName("backdrop_path")] string? BackdropPath,
        [property: JsonPropertyName("overview")] string? Overview,
        [property: JsonPropertyName("tagline")] string? Tagline,
        [property: JsonPropertyName("runtime")] int? Runtime,
        [property: JsonPropertyName("vote_average")] double? VoteAverage,
        [property: JsonPropertyName("genres")] List<GeneroTmdb>? Genres,
        [property: JsonPropertyName("credits")] CreditosTmdb? Credits,
        [property: JsonPropertyName("videos")] VideosTmdb? Videos,
        [property: JsonPropertyName("recommendations")] RespuestaPaginada? Recommendations);

    private sealed record GeneroTmdb([property: JsonPropertyName("name")] string Name);

    private sealed record CreditosTmdb(
        [property: JsonPropertyName("cast")] List<ActorTmdb> Cast,
        [property: JsonPropertyName("crew")] List<EquipoTmdb> Crew);

    private sealed record ActorTmdb(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("character")] string? Character,
        [property: JsonPropertyName("profile_path")] string? ProfilePath,
        [property: JsonPropertyName("order")] int Order);

    private sealed record EquipoTmdb(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("job")] string? Job);

    private sealed record VideosTmdb([property: JsonPropertyName("results")] List<VideoTmdb> Results);

    private sealed record VideoTmdb(
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("site")] string? Site,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("iso_639_1")] string? Iso639);
}

// ── Lo que ve el cliente ────────────────────────────────────────────────

// EnBiblioteca = está en tu biblioteca con archivo: se puede reproducir.
public record ItemCatalogo(int TmdbId, string Title, string? Year, string? PosterUrl, double? Rating, bool EnBiblioteca);

public record Persona(string Name, string? Character, string? PhotoUrl);

public record FichaCatalogo(
    int TmdbId, string Title, string? OriginalTitle, string? Year,
    string? PosterUrl, string? BackdropUrl, string? Overview, string? Tagline,
    int? Runtime, double? Rating, List<string> Genres, List<string> Directors,
    List<Persona> Cast, string? TrailerYoutubeKey, List<ItemCatalogo> Recommendations,
    bool EnBiblioteca, bool TieneArchivo);
