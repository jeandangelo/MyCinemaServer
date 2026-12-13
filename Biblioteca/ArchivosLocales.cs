using System.Text.RegularExpressions;

namespace MyCinemaServer.Biblioteca;

// Los archivos de video de la carpeta de películas (unidad rclone) y cómo
// adivinar qué película es cada uno a partir del nombre. Es el equivalente
// web del escaneo de LocalLibraryService en la app WPF.
public static partial class ArchivosLocales
{
    // Mismas extensiones que la app WPF, más las que el servidor ya sabe servir.
    private static readonly HashSet<string> Extensiones =
        new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".m4v", ".mov", ".webm" };

    public record Archivo(string RutaCompleta, string RutaRelativa, string Nombre, long Bytes);

    // Resultado del escaneo. Error != null => la RAÍZ no se pudo leer (el
    // cliente lo muestra tal cual). CarpetasConError = subcarpetas que fallaron
    // y se saltaron: el resto de la lista sigue siendo útil.
    public record Escaneo(List<Archivo> Archivos, List<string> CarpetasConError, string? Error);

    // Recorrido manual, carpeta por carpeta, en vez de un solo
    // EnumerateFiles(AllDirectories). Motivo: sobre el montaje rclone una
    // lectura de directorio puede fallar de forma transitoria (la corrupción
    // TLS de esta máquina, ver CLAUDE.md, aparece como IOException) y con la
    // enumeración recursiva UN fallo en UNA subcarpeta tiraba el escaneo
    // entero. Aquí cada carpeta se reintenta una vez y, si sigue fallando, se
    // salta y se informa.
    //
    // El timeout es global: un montaje colgado no puede colgar el request.
    public static async Task<Escaneo> EscanearAsync(string raiz, TimeSpan timeout, ILogger log)
    {
        var archivos = new List<Archivo>();
        var conError = new List<string>();
        using var cts = new CancellationTokenSource(timeout);

        var trabajo = Task.Run(() =>
        {
            var pendientes = new Queue<string>();
            pendientes.Enqueue(raiz);
            while (pendientes.Count > 0 && !cts.IsCancellationRequested)
            {
                var dir = pendientes.Dequeue();
                var (entradas, motivo) = LeerDirectorio(dir, log);
                if (entradas is null)
                {
                    // El motivo real va en el mensaje: "no se pudo leer" a secas
                    // no distingue una unidad ausente de un permiso o un corte.
                    if (dir == raiz) return $"No se pudo leer {raiz} ({motivo}). Revisa que el montaje rclone esté activo.";
                    lock (archivos) conError.Add(Path.GetRelativePath(raiz, dir));
                    continue;
                }
                foreach (var e in entradas)
                {
                    if (e.IsDirectory) { pendientes.Enqueue(e.Ruta); continue; }
                    if (!Extensiones.Contains(Path.GetExtension(e.Ruta))) continue;
                    // lock: si vence el timeout, el request lee la lista mientras
                    // este hilo todavía puede estar agregando.
                    lock (archivos)
                        archivos.Add(new Archivo(e.Ruta, Path.GetRelativePath(raiz, e.Ruta),
                                                 Path.GetFileNameWithoutExtension(e.Ruta), e.Bytes));
                }
            }
            return cts.IsCancellationRequested
                ? $"La carpeta tardó más de {timeout.TotalSeconds:0} s en responder; se muestra lo que alcanzó a leer."
                : null;
        });

        string? error;
        try { error = await trabajo.WaitAsync(timeout + TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { error = $"{raiz} no respondió en {timeout.TotalSeconds:0} s."; }

        lock (archivos)
        {
            var copia = archivos.OrderBy(a => a.RutaRelativa, StringComparer.OrdinalIgnoreCase).ToList();
            var saltadas = conError.ToList();
            // Si se leyó algo, el error de tiempo pasa a ser un aviso: la lista parcial sirve.
            if (error is not null && copia.Count > 0) saltadas.Add("(tiempo agotado: lista incompleta)");
            return new Escaneo(copia, saltadas, copia.Count == 0 ? error : null);
        }
    }

    private record Entrada(string Ruta, bool IsDirectory, long Bytes);

    // null = no se pudo leer ni al segundo intento. Se usa DirectoryInfo para
    // que tamaño y tipo vengan en la misma lectura (sin una consulta extra por
    // archivo sobre la unidad de red).
    private static (List<Entrada>? Entradas, string? Motivo) LeerDirectorio(string dir, ILogger log)
    {
        string? motivo = null;
        for (int intento = 1; intento <= 2; intento++)
        {
            try
            {
                return (new DirectoryInfo(dir)
                    .EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true })
                    .Select(i => new Entrada(i.FullName, i is DirectoryInfo,
                                             i is FileInfo f ? SafeLength(f) : 0))
                    .ToList(), null);
            }
            catch (Exception e)
            {
                motivo = $"{e.GetType().Name}: {e.Message}";
                log.LogWarning("No se pudo leer {Dir} (intento {I}): {Tipo}: {Msg}",
                    dir, intento, e.GetType().Name, e.Message);
                if (intento == 1) Thread.Sleep(500);
            }
        }
        return (null, motivo);
    }

    private static long SafeLength(FileInfo f)
    {
        try { return f.Length; } catch { return 0; }
    }

    // Resuelve una ruta RELATIVA que manda el cliente a una ruta completa
    // DENTRO de la raíz. Path traversal: "..\..\Windows\algo.mp4" se normaliza
    // con GetFullPath y se rechaza si queda fuera de la carpeta de películas.
    public static string? Resolver(string raiz, string? relativa)
    {
        if (string.IsNullOrWhiteSpace(relativa) || Path.IsPathRooted(relativa)) return null;
        var raizCompleta = Path.GetFullPath(raiz);
        if (!raizCompleta.EndsWith(Path.DirectorySeparatorChar)) raizCompleta += Path.DirectorySeparatorChar;
        var completa = Path.GetFullPath(Path.Combine(raizCompleta, relativa));
        if (!completa.StartsWith(raizCompleta, StringComparison.OrdinalIgnoreCase)) return null;
        if (!Extensiones.Contains(Path.GetExtension(completa))) return null;
        return completa;
    }

    // ── Sugerencia de búsqueda a partir del nombre ────────────────────────
    // "Oldboy.2003.1080p.BluRay.x264-YIFY" → ("Oldboy", "2003")
    // "Amores Perros (2000) [720p]"         → ("Amores Perros", "2000")

    [GeneratedRegex(@"[\[\(]?\b(19[2-9]\d|20[0-4]\d)\b[\]\)]?")]
    private static partial Regex Anio();

    // A partir de la primera marca técnica, lo que sigue es ruido de release.
    [GeneratedRegex(@"\b(2160p|1080p|720p|480p|4k|uhd|hdr|bluray|blu-ray|brrip|bdrip|webrip|web-dl|web|dvdrip|hdrip|x264|x265|h264|h265|hevc|aac|ac3|dts|remux|proper|repack|extended|unrated|subs?|dual|latino|castellano|vose?)\b",
                    RegexOptions.IgnoreCase)]
    private static partial Regex Tecnico();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Espacios();

    public static (string Texto, string? Anio) Sugerencia(string nombre)
    {
        var t = nombre.Replace('.', ' ').Replace('_', ' ');
        string? anio = null;

        var m = Anio().Match(t);
        // El año solo corta si no es lo primero (hay películas llamadas "1917").
        if (m.Success && m.Index > 0)
        {
            anio = m.Groups[1].Value;
            t = t[..m.Index];
        }
        var tec = Tecnico().Match(t);
        if (tec.Success && tec.Index > 0) t = t[..tec.Index];

        t = Regex.Replace(t, @"[\[\]\(\)\{\}]", " ");
        t = Espacios().Replace(t, " ").Trim(' ', '-');
        return (t.Length > 0 ? t : nombre, anio);
    }
}
