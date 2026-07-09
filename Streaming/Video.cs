using System.Diagnostics;
using System.Globalization;

namespace MyCinemaServer.Streaming;

// Cómo se sirve cada archivo de video:
//  - MP4/M4V/MOV/WEBM: directo con range processing (seek nativo del navegador).
//  - MKV: el navegador no lo reproduce nativo → remux al vuelo con ffmpeg
//    (-c copy hacia MP4 fragmentado, stdout pipeado a la respuesta). Sin
//    recompresión: CPU casi nula, calidad idéntica.
//  - Transcodificación real (HEVC u otros códecs incompatibles): FUERA de
//    alcance por ahora; TODO documentado en README.md.
public static class Video
{
    private static readonly string[] ExtensionesDirectas = { ".mp4", ".m4v", ".mov", ".webm" };

    // Detección por extensión (suficiente para la biblioteca actual);
    // si aparecen contenedores ambiguos, el paso siguiente es ffprobe.
    public static bool RequiereRemux(string path) =>
        !ExtensionesDirectas.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static string ContentTypeDirecto(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            _ => "video/mp4",
        };

    // Chequeo "¿el archivo responde?" sobre la unidad rclone, en segundo
    // plano y con timeout (mismo patrón que ArchivoAccesibleAsync en la app
    // WPF: si la primera consulta falla, enumerar el directorio despierta el
    // montaje y se reintenta). Sin esto, un montaje colgado cuelga el request.
    public static async Task<bool> AccesibleAsync(string path, TimeSpan timeout)
    {
        try
        {
            var chequeo = Task.Run(() =>
            {
                if (File.Exists(path)) return true;
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.EnumerateFiles(dir).FirstOrDefault();
                }
                catch { /* el directorio tampoco responde; cae al reintento */ }
                return File.Exists(path);
            });
            return await chequeo.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // Remux MKV → MP4 fragmentado escribiendo directo al body de la
    // respuesta. `inicioSegundos` permite reanudar/saltar: -ss ANTES de -i
    // corta por keyframe sin decodificar (rápido incluso sobre rclone).
    public static async Task RemuxAsync(
        string ffmpegPath, string archivo, double inicioSegundos,
        Stream salida, CancellationToken ct, ILogger log)
    {
        var ss = inicioSegundos > 0
            ? $"-ss {inicioSegundos.ToString("0.###", CultureInfo.InvariantCulture)} "
            : "";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = $"-v error {ss}-i \"{archivo}\" -c copy " +
                        "-movflags frag_keyframe+empty_moov -f mp4 pipe:1",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"No se pudo iniciar ffmpeg ({ffmpegPath})");

        // El stderr se drena en paralelo: si no, ffmpeg se bloquea al llenarse
        // el pipe y el stream se congela a mitad de película.
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(salida, ct);
            var stderr = await stderrTask;
            if (!string.IsNullOrWhiteSpace(stderr))
                log.LogWarning("ffmpeg ({Archivo}): {Stderr}", Path.GetFileName(archivo), stderr.Trim());
        }
        catch (OperationCanceledException)
        {
            // El cliente cerró el player o saltó a otro punto: normal.
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch { /* ya salió */ }
        }
    }
}
