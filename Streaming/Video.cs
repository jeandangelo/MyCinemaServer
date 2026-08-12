using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace MyCinemaServer.Streaming;

// Cómo se sirve cada archivo de video. La decisión ya NO se toma por extensión
// (un .mkv puede traer h264 perfectamente compatible o HEVC que el navegador no
// decodifica): se consulta ffprobe y se elige la vía más barata que funcione.
//
// Orden de preferencia, de más barato a más caro:
//   1. Directo   — MP4 con h264+aac. Range requests: seek libre del navegador.
//   2. Remux     — contenedor incompatible, códecs válidos. Sin recompresión.
//   3. Audio     — video válido, audio que el navegador no entiende (DTS, EAC3,
//                  TrueHD). Se copia el video y solo se recodifica el audio.
//   4. Completo  — video incompatible (HEVC, VC-1, XviD). Transcodificación con
//                  NVENC, sin sacar los frames de la GPU.
public static class Video
{
    private static readonly string[] ExtensionesMp4 = { ".mp4", ".m4v", ".mov" };

    // Códecs que los navegadores modernos decodifican sin ayuda.
    private static readonly string[] VideoOk = { "h264" };
    private static readonly string[] AudioOk = { "aac", "mp3", "opus", "vorbis", "flac" };

    public enum Estrategia { Directo, Remux, TranscodeAudio, TranscodeCompleto }

    public sealed record InfoMedia(
        string VideoCodec, string AudioCodec, int Ancho, int Alto, string PixFmt)
    {
        public bool VideoCompatible => VideoOk.Contains(VideoCodec);
        public bool AudioCompatible => AudioOk.Contains(AudioCodec);
        public bool EsDiezBits => PixFmt.Contains("10le") || PixFmt.Contains("10be");
    }

    // ffprobe cuesta una lectura sobre la unidad rclone; el resultado no cambia
    // mientras el archivo no cambie, así que se cachea por ruta. El caché muere
    // con el proceso, que es exactamente cuando puede haber cambiado la config.
    private static readonly ConcurrentDictionary<string, InfoMedia> _cache = new();

    // Pista para el catálogo: ¿este archivo se va a generar al vuelo y por tanto
    // NO admite seek nativo del navegador? El cliente la usa para elegir entre
    // barra de progreso normal y "reanudar con ?t=".
    //
    // No puede llamar a ffprobe: el listado son 12+ archivos sobre rclone en
    // cada petición. Así que consulta el caché —si la película ya se reprodujo
    // alguna vez, la respuesta es exacta— y si no hay nada cae a la extensión.
    // Es conservadora a propósito: ante la duda dice "sí requiere proceso",
    // porque prometer un seek que no existe rompe el reproductor, mientras que
    // negar uno que sí existe solo lo degrada.
    public static bool RequiereProcesamiento(string archivo)
    {
        if (_cache.TryGetValue(archivo, out var info))
            return Decidir(archivo, info) != Estrategia.Directo;

        return !ExtensionesMp4.Contains(Path.GetExtension(archivo).ToLowerInvariant());
    }

    public static string ContentTypeDirecto(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            _ => "video/mp4",
        };

    // Chequeo "¿el archivo responde?" sobre la unidad rclone, en segundo plano
    // y con timeout (mismo patrón que ArchivoAccesibleAsync en la app WPF: si la
    // primera consulta falla, enumerar el directorio despierta el montaje y se
    // reintenta). Sin esto, un montaje colgado cuelga el request.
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

    // ── Análisis ─────────────────────────────────────────────────────────────

    public static async Task<InfoMedia?> AnalizarAsync(
        string ffprobePath, string archivo, ILogger log, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(archivo, out var cacheado)) return cacheado;

        var psi = new ProcessStartInfo
        {
            FileName = ffprobePath,
            Arguments = "-v error -select_streams v:0 -show_entries " +
                        "stream=codec_name,width,height,pix_fmt " +
                        $"-of json \"{archivo}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            var info = await EjecutarProbe(psi, ct);
            if (info is null) return null;

            // Segunda pasada para el audio: separarlas mantiene el parseo trivial.
            psi.Arguments = "-v error -select_streams a:0 -show_entries " +
                            $"stream=codec_name -of json \"{archivo}\"";
            var audio = await LeerCodecAudio(psi, ct);

            var completo = info with { AudioCodec = audio ?? "" };
            _cache[archivo] = completo;
            log.LogInformation("ffprobe {Archivo}: {V}/{A} {W}x{H} {P}",
                Path.GetFileName(archivo), completo.VideoCodec, completo.AudioCodec,
                completo.Ancho, completo.Alto, completo.PixFmt);
            return completo;
        }
        catch (Exception ex)
        {
            // Sin análisis se cae al comportamiento anterior (decidir por extensión).
            log.LogWarning("ffprobe falló para {Archivo}: {Error}", Path.GetFileName(archivo), ex.Message);
            return null;
        }
    }

    private static async Task<InfoMedia?> EjecutarProbe(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("no se pudo iniciar ffprobe");
        var salida = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        using var doc = JsonDocument.Parse(salida);
        if (!doc.RootElement.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
            return null;

        var s = streams[0];
        return new InfoMedia(
            s.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "",
            "",
            s.TryGetProperty("width", out var w) ? w.GetInt32() : 0,
            s.TryGetProperty("height", out var h) ? h.GetInt32() : 0,
            s.TryGetProperty("pix_fmt", out var p) ? p.GetString() ?? "" : "");
    }

    private static async Task<string?> LeerCodecAudio(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi);
        if (proc is null) return null;
        var salida = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        using var doc = JsonDocument.Parse(salida);
        if (!doc.RootElement.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
            return null;
        return streams[0].TryGetProperty("codec_name", out var c) ? c.GetString() : null;
    }

    // ── Decisión ─────────────────────────────────────────────────────────────

    public static Estrategia Decidir(string archivo, InfoMedia? info)
    {
        var esMp4 = ExtensionesMp4.Contains(Path.GetExtension(archivo).ToLowerInvariant());

        // Sin análisis: comportamiento anterior, decidir por extensión.
        if (info is null) return esMp4 ? Estrategia.Directo : Estrategia.Remux;

        if (!info.VideoCompatible) return Estrategia.TranscodeCompleto;
        if (!info.AudioCompatible) return Estrategia.TranscodeAudio;
        return esMp4 ? Estrategia.Directo : Estrategia.Remux;
    }

    // ── Streaming ────────────────────────────────────────────────────────────

    // Escribe MP4 fragmentado directo al body de la respuesta.
    // `inicioSegundos` permite reanudar: -ss ANTES de -i corta por keyframe sin
    // decodificar (rápido incluso sobre rclone).
    public static async Task ServirAsync(
        string ffmpegPath, string archivo, Estrategia estrategia, InfoMedia? info,
        double inicioSegundos, int anchoMaximo, Stream salida, CancellationToken ct, ILogger log)
    {
        var args = ConstruirArgumentos(archivo, estrategia, info, inicioSegundos, anchoMaximo);
        log.LogInformation("{Estrategia} {Archivo}", estrategia, Path.GetFileName(archivo));

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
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

    internal static string ConstruirArgumentos(
        string archivo, Estrategia estrategia, InfoMedia? info,
        double inicioSegundos, int anchoMaximo)
    {
        var ss = inicioSegundos > 0
            ? $"-ss {inicioSegundos.ToString("0.###", CultureInfo.InvariantCulture)} "
            : "";

        // Decodificación en GPU SOLO para transcodificación completa. Medido en
        // una RTX 4060: sacar los frames a memoria del sistema para convertir
        // 10→8 bits y volver a subirlos deja el encode en 0.97x (por debajo de
        // tiempo real). Manteniéndolos en la GPU sube a 3.06x. Para remux y
        // copia de video no aplica: ahí no se decodifica nada.
        var hw = estrategia == Estrategia.TranscodeCompleto
            ? "-hwaccel cuda -hwaccel_output_format cuda "
            : "";

        // Mapeo explícito del primer video y el primer audio. Sin esto se
        // arrastran streams extra (carátulas mjpeg, pistas de audio múltiples)
        // que rompen el muxer de MP4 fragmentado.
        var mapa = "-map 0:v:0 -map 0:a:0? ";

        var codecs = estrategia switch
        {
            Estrategia.Remux          => "-c copy",
            Estrategia.TranscodeAudio => "-c:v copy -c:a aac -b:a 192k",
            Estrategia.TranscodeCompleto => ConstruirVideoGpu(info, anchoMaximo) + " -c:a aac -b:a 192k",
            _                         => "-c copy",
        };

        return $"-v error {hw}{ss}-i \"{archivo}\" {mapa}{codecs} " +
               "-movflags frag_keyframe+empty_moov -f mp4 pipe:1";
    }

    private static string ConstruirVideoGpu(InfoMedia? info, int anchoMaximo)
    {
        // scale_cuda hace conversión de formato Y reescalado sin salir de la GPU.
        // format=yuv420p es obligatorio con fuentes de 10 bits: h264_nvenc no
        // acepta p010 y ffmpeg CRASHEA (no da un error limpio) si se omite.
        var filtro = info is not null && anchoMaximo > 0 && info.Ancho > anchoMaximo
            ? $"-vf scale_cuda={anchoMaximo}:-2:format=yuv420p "
            : "-vf scale_cuda=format=yuv420p ";

        return filtro + "-c:v h264_nvenc -preset p4 -b:v 5M -maxrate 8M -bufsize 10M";
    }
}
