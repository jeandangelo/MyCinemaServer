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

    // Enumerar un montaje rclone puede colgarse igual que leerlo: siempre con
    // timeout. null = la unidad no respondió (el cliente muestra un 503 claro).
    public static async Task<List<Archivo>?> EscanearAsync(string raiz, TimeSpan timeout)
    {
        try
        {
            return await Task.Run(() =>
            {
                if (!Directory.Exists(raiz)) return null;
                return Directory.EnumerateFiles(raiz, "*.*", SearchOption.AllDirectories)
                    .Where(f => Extensiones.Contains(Path.GetExtension(f)))
                    .Select(f =>
                    {
                        long bytes = 0;
                        try { bytes = new FileInfo(f).Length; } catch { /* tamaño opcional */ }
                        return new Archivo(f, Path.GetRelativePath(raiz, f),
                                           Path.GetFileNameWithoutExtension(f), bytes);
                    })
                    .OrderBy(a => a.RutaRelativa, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }).WaitAsync(timeout);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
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
