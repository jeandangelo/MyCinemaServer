using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace MyCinemaServer.Streaming;

// Subtítulos para el reproductor web.
//
// EL PROBLEMA DE FONDO: los navegadores NO entienden .srt. El elemento <video>
// solo acepta WebVTT (.vtt) en su <track>. Da igual que el .srt esté junto a la
// película: hay que convertirlo y servirlo por HTTP.
//
// Tres orígenes posibles, en orden de coste:
//   1. Archivo externo junto al video (.srt/.vtt/.ass). Barato: se lee un
//      archivo de pocos KB.
//   2. Pista de TEXTO incrustada en el contenedor (subrip, ass, mov_text).
//      Caro: en un MKV las pistas van entrelazadas con el video, así que
//      extraerlas obliga a recorrer el archivo entero. Se hace una vez y se
//      cachea.
//   3. Pista de IMAGEN incrustada (hdmv_pgs_subtitle, dvd_subtitle). NO SE
//      PUEDE convertir a texto: son mapas de bits y harían falta OCR. Se
//      ignoran a propósito, en vez de fallar de forma confusa.
public sealed class Subtitulos
{
    private static readonly string[] ExtensionesExternas = { ".srt", ".vtt", ".ass", ".ssa" };

    // Códecs de subtítulo basados en TEXTO. Los que no estén aquí (pgs, dvdsub)
    // son imágenes y no sirven para un <track>.
    private static readonly string[] CodecsTexto = { "subrip", "ass", "ssa", "mov_text", "webvtt", "text" };

    private readonly string _ffmpeg;
    private readonly string _ffprobe;
    private readonly string _cache;
    private readonly ILogger _log;

    // Una conversión por película; el resultado no cambia mientras el archivo
    // no cambie. Guarda la ruta del .vtt, o null si se comprobó que no hay.
    private readonly ConcurrentDictionary<string, string?> _resultados = new();

    public Subtitulos(string ffmpegPath, string ffprobePath, ILogger log)
    {
        _ffmpeg = ffmpegPath;
        _ffprobe = ffprobePath;
        _log = log;
        _cache = Path.Combine(Path.GetTempPath(), "MyCinemaServer", "subs");
        Directory.CreateDirectory(_cache);
    }

    public async Task<string?> ObtenerVttAsync(string archivo, CancellationToken ct)
    {
        if (_resultados.TryGetValue(archivo, out var cacheado))
            return cacheado is not null && File.Exists(cacheado) ? cacheado : null;

        var destino = Path.Combine(_cache, NombreCache(archivo));
        if (File.Exists(destino))
        {
            _resultados[archivo] = destino;
            return destino;
        }

        var resultado = await GenerarAsync(archivo, destino, ct);
        _resultados[archivo] = resultado;
        return resultado;
    }

    private async Task<string?> GenerarAsync(string archivo, string destino, CancellationToken ct)
    {
        // 1. Externo junto al video. Se busca en la MISMA carpeta que el
        //    archivo, así funciona tanto con las películas sueltas como con las
        //    que viven en su propia carpeta (Sombre/Sombre.mp4 + Sombre.srt).
        var externo = BuscarExterno(archivo);
        if (externo is not null)
        {
            _log.LogInformation("Subtítulos: externo {Sub}", Path.GetFileName(externo));
            return await ConvertirAsync($"-i \"{externo}\"", destino, ct);
        }

        // 2. Pista de texto incrustada.
        var indice = await BuscarPistaTextoAsync(archivo, ct);
        if (indice is not null)
        {
            _log.LogInformation("Subtítulos: pista incrustada #{I} de {Archivo} (puede tardar: " +
                                "hay que recorrer el archivo)", indice, Path.GetFileName(archivo));
            return await ConvertirAsync($"-i \"{archivo}\" -map 0:{indice}", destino, ct);
        }

        _log.LogInformation("Subtítulos: {Archivo} no tiene ninguno utilizable", Path.GetFileName(archivo));
        return null;
    }

    private static string? BuscarExterno(string archivo)
    {
        var dir = Path.GetDirectoryName(archivo);
        if (string.IsNullOrEmpty(dir)) return null;
        var baseNombre = Path.GetFileNameWithoutExtension(archivo);

        foreach (var ext in ExtensionesExternas)
        {
            var cand = Path.Combine(dir, baseNombre + ext);
            if (File.Exists(cand)) return cand;
        }
        return null;
    }

    // Devuelve el índice ABSOLUTO de la primera pista de subtítulo de texto.
    // Se usa el índice absoluto y no "0:s:0" porque la primera pista de
    // subtítulo puede ser de imagen (Oldboy tiene dos subrip y una PGS; Fearless
    // solo PGS) y entonces la conversión fallaría.
    private async Task<int?> BuscarPistaTextoAsync(string archivo, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffprobe,
            Arguments = "-v error -select_streams s -show_entries stream=index,codec_name " +
                        $"-of json \"{archivo}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var salida = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            using var doc = JsonDocument.Parse(salida);
            if (!doc.RootElement.TryGetProperty("streams", out var streams)) return null;

            foreach (var s in streams.EnumerateArray())
            {
                var codec = s.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "";
                if (CodecsTexto.Contains(codec) && s.TryGetProperty("index", out var i))
                    return i.GetInt32();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Subtítulos: ffprobe falló en {Archivo}: {E}", Path.GetFileName(archivo), ex.Message);
        }
        return null;
    }

    private async Task<string?> ConvertirAsync(string entrada, string destino, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpeg,
            Arguments = $"-v error -y {entrada} -c:s webvtt \"{destino}\"",
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var err = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode == 0 && File.Exists(destino) && new FileInfo(destino).Length > 0)
                return destino;

            _log.LogWarning("Subtítulos: la conversión falló ({Codigo}): {Err}", proc.ExitCode, err.Trim());
        }
        catch (Exception ex)
        {
            _log.LogWarning("Subtítulos: error convirtiendo: {E}", ex.Message);
        }
        return null;
    }

    // Nombre estable y seguro para el archivo cacheado: la ruta original lleva
    // caracteres que no valen en un nombre de archivo.
    private static string NombreCache(string archivo)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(archivo.ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16] + ".vtt";
    }
}
