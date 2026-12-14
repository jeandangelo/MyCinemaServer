using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace MyCinemaServer.Escenas;

// ÚNICO punto de escritura del servidor en el banco de escenas (el de
// CineReel). Hace lo mismo que la tecla [O] del player WPF: guarda el corte
// con tags vacíos y source "manual", sin etiquetar. El etiquetado se sigue
// haciendo en el Etiquetador de la app WPF.
//
// El formato NO lo define este repo: es SCHEMA.md (schema_version 2) del
// repo CineReel, y su espejo de referencia es SceneBankService.cs de
// MyCinema. Aquí se replica solo el caso "agregar escena":
//  - scenes/<tmdbId>.json: se lee como JSON genérico y se le AGREGA una
//    escena. Todo lo demás (escenas ya etiquetadas, géneros, watchings,
//    campos que no conocemos) se conserva tal cual.
//  - ids estables "<tmdb>-NN": máximo existente + 1, nunca se renumera.
//  - timestamps "HH:MM:SS.mmm".
//  - escritura atómica (*.tmp + rename) para que CineReel nunca lea un
//    archivo a medias, y movies.json (índice) regenerado después.
public sealed class BancoEscenas
{
    // Mismo default que la app WPF (SceneBankService.RutaPorDefecto).
    private const string RutaPorDefecto = @"C:\CineReel\scene_bank";

    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // Sin esto, escribir un JsonNode con valores sueltos (p. ej. un string
        // que vino de JsonValue.Create) revienta en .NET 8.
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    // Dos cortes seguidos desde el celular no deben pisarse entre sí.
    private readonly SemaphoreSlim _candado = new(1, 1);

    public string Ruta { get; }

    public BancoEscenas(IConfiguration config)
    {
        Ruta = ResolverRuta(config["MyCinema:SceneBankPath"]);
    }

    // Orden: appsettings (si alguien lo fija) → el settings.json de la app
    // WPF (así ambos escriben SIEMPRE en el mismo banco) → default histórico.
    private static string ResolverRuta(string? configurada)
    {
        if (!string.IsNullOrWhiteSpace(configurada))
            return Environment.ExpandEnvironmentVariables(configurada.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            var settings = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MyCinema", "settings.json");
            if (File.Exists(settings))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settings));
                if (doc.RootElement.TryGetProperty("scene_bank", out var p)
                    && p.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(p.GetString()))
                    return p.GetString()!;
            }
        }
        catch { /* settings corrupto: igual que la app, se usa el default */ }
        return RutaPorDefecto;
    }

    // Lo que la escena necesita saber de la película (sale de LocalMovie y,
    // el director, de TMDB; igual que en el player WPF).
    public record DatosPelicula(int TmdbId, string Title, string? Director, int Year,
                                string? FilePath, double? Rating);

    public record EscenaGuardada(string Id, string In, string Out);

    public async Task<EscenaGuardada> AgregarAsync(DatosPelicula peli, TimeSpan tsIn, TimeSpan tsOut)
    {
        await _candado.WaitAsync();
        try
        {
            var scenesDir = Path.Combine(Ruta, "scenes");
            Directory.CreateDirectory(scenesDir);
            var path = Path.Combine(scenesDir, $"{peli.TmdbId}.json");

            var data = File.Exists(path)
                ? JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
            MigrarV2(data);

            // Metadata de la película: mismas reglas que AddSceneAsync del WPF.
            data["schema_version"] = 2;
            data["tmdb_id"] = peli.TmdbId;
            // El título del banco es el "título para reels" (lo resuelve la app
            // WPF al puntuar). Si ya hay uno, no se pisa con el título en español.
            if (string.IsNullOrWhiteSpace(Texto(data, "title"))) data["title"] = peli.Title;
            // Sin TMDB no hay director: no se borra el que ya estuviera.
            if (!string.IsNullOrWhiteSpace(peli.Director) || data["director"] is null)
                data["director"] = peli.Director ?? "";
            if (peli.Year > 0 || data["year"] is null) data["year"] = peli.Year;
            data["file"] = (peli.FilePath ?? "").Replace('\\', '/');
            // El rating SOLO se pisa con un valor real (mismo arreglo que el WPF).
            if (peli.Rating is > 0) data["rating"] = peli.Rating.Value;
            else if (data["rating"] is null) data["rating"] = 0.0;
            foreach (var lista in new[] { "genres", "keywords", "watchings" })
                if (data[lista] is not JsonArray) data[lista] = new JsonArray();
            if (data["original_language"] is null) data["original_language"] = null;

            if (data["scenes"] is not JsonArray escenas) data["scenes"] = escenas = new JsonArray();

            var id = SiguienteId(peli.TmdbId, escenas);
            var escena = new EscenaGuardada(id, FormatearTs(tsIn), FormatearTs(tsOut));
            // Mismos campos y valores por defecto que SceneBankScene del WPF.
            escenas.Add(new JsonObject
            {
                ["id"] = escena.Id,
                ["in"] = escena.In,
                ["out"] = escena.Out,
                ["tags"] = new JsonArray(),
                ["mood"] = null,
                ["intensity"] = 3,
                ["note"] = null,
                ["intro_candidate"] = false,
                ["source"] = "manual",
                ["look_override"] = null,
                ["audio_peak"] = false,
            });

            var ordenado = Ordenar(data);
            await ReintentarAsync(() => EscribirAtomicoAsync(path, ordenado.ToJsonString(_json)));

            // El índice es derivado: si falla, se regenera en el próximo corte
            // (aquí o en la app WPF). Nunca tumba una escena que ya está en disco.
            try { await RegenerarIndiceAsync(scenesDir); } catch { }

            return escena;
        }
        finally { _candado.Release(); }
    }

    // Mismo orden de campos que escribe la app WPF (SceneBankFile), para que
    // un diff entre un archivo tocado aquí y uno tocado allá sea solo la escena.
    // Los campos que no conocemos van al final, sin perderse.
    private static readonly string[] OrdenCampos =
    {
        "schema_version", "tmdb_id", "title", "director", "year", "file", "rating",
        "genres", "keywords", "original_language", "watchings", "scenes",
    };

    private static JsonObject Ordenar(JsonObject data)
    {
        var props = data.ToList();
        data.Clear();   // suelta los nodos para poder colgarlos del nuevo objeto
        var resultado = new JsonObject();
        foreach (var clave in OrdenCampos)
            if (props.FirstOrDefault(p => p.Key == clave) is { Key: not null } p) resultado[p.Key] = p.Value;
        foreach (var p in props.Where(p => !OrdenCampos.Contains(p.Key))) resultado[p.Key] = p.Value;
        return resultado;
    }

    // v1 → v2: watched_at (texto) pasa a watchings; toda escena lleva source.
    private static void MigrarV2(JsonObject data)
    {
        if (data["watchings"] is not JsonArray w) data["watchings"] = w = new JsonArray();
        var legacy = Texto(data, "watched_at");
        if (!string.IsNullOrWhiteSpace(legacy) && w.Count == 0) w.Add(legacy);
        data.Remove("watched_at");
        if (data["scenes"] is JsonArray escenas)
            foreach (var s in escenas.OfType<JsonObject>())
                if (string.IsNullOrWhiteSpace(Texto(s, "source"))) s["source"] = "manual";
    }

    private static string? Texto(JsonObject o, string clave) =>
        o[clave] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string SiguienteId(int tmdbId, JsonArray escenas)
    {
        int max = 0;
        foreach (var s in escenas.OfType<JsonObject>())
        {
            var partes = (Texto(s, "id") ?? "").Split('-');
            if (partes.Length == 2 && int.TryParse(partes[1], out int n) && n > max) max = n;
        }
        return $"{tmdbId}-{max + 1:00}";
    }

    private static string FormatearTs(TimeSpan t) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";

    // movies.json: mismos campos y orden que RegenerarIndiceAsync del WPF.
    private static async Task RegenerarIndiceAsync(string scenesDir)
    {
        var movies = new JsonArray();
        foreach (var f in Directory.EnumerateFiles(scenesDir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                if (JsonNode.Parse(await File.ReadAllTextAsync(f)) is not JsonObject m) continue;
                MigrarV2(m);
                movies.Add(new JsonObject
                {
                    ["tmdb_id"] = m["tmdb_id"]?.DeepClone(),
                    ["title"] = m["title"]?.DeepClone(),
                    ["year"] = m["year"]?.DeepClone() ?? 0,
                    ["director"] = m["director"]?.DeepClone(),
                    ["rating"] = m["rating"]?.DeepClone() ?? 0.0,
                    ["genres"] = m["genres"]?.DeepClone() ?? new JsonArray(),
                    ["keywords"] = m["keywords"]?.DeepClone() ?? new JsonArray(),
                    ["original_language"] = m["original_language"]?.DeepClone(),
                    ["watchings"] = m["watchings"]?.DeepClone() ?? new JsonArray(),
                    ["scene_count"] = (m["scenes"] as JsonArray)?.Count ?? 0,
                    ["file"] = m["file"]?.DeepClone(),
                });
            }
            catch { /* archivo a medias o corrupto: no rompe el índice */ }
        }
        var index = new JsonObject { ["schema_version"] = 2, ["movies"] = movies };
        await EscribirAtomicoAsync(Path.Combine(Path.GetDirectoryName(scenesDir)!, "movies.json"),
                                   index.ToJsonString(_json));
    }

    private static async Task EscribirAtomicoAsync(string path, string contenido)
    {
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, contenido);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task ReintentarAsync(Func<Task> operacion, int intentos = 3)
    {
        for (int i = 1; ; i++)
        {
            try { await operacion(); return; }
            catch (IOException) when (i < intentos) { await Task.Delay(400 * i); }
        }
    }
}
