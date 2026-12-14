using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace MyCinemaServer.Streaming;

// HLS (HTTP Live Streaming): en vez de un stream continuo por pipe, ffmpeg
// escribe segmentos .ts de unos segundos y una lista .m3u8 que los enumera.
//
// POR QUÉ es necesario y no una mejora opcional:
// iOS Safari exige soporte de rangos de bytes para reproducir video. El MP4
// fragmentado por pipe responde 200 chunked sin Accept-Ranges — y no puede
// hacer otra cosa, porque con empty_moov el archivo ni siquiera declara su
// duración (síntoma visible: la duración "crece" mientras reproduce). Safari
// se niega; Chrome lo tolera tratándolo como transmisión en vivo.
//
// Con HLS cada segmento es un archivo normal, con tamaño conocido y servido
// como archivo estático. Apple inventó el formato: iOS lo reproduce nativo.
public sealed class Hls
{
    private readonly string _raiz;
    private readonly string _ffmpeg;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<int, Sesion> _sesiones = new();

    public Hls(string ffmpegPath, ILogger log)
    {
        _ffmpeg = ffmpegPath;
        _log = log;
        _raiz = Path.Combine(Path.GetTempPath(), "MyCinemaServer", "hls");

        // Los segmentos son caché puro y pesan GB. Se limpian al arrancar: si
        // el servidor se reinició, cualquier sesión previa quedó huérfana.
        try
        {
            if (Directory.Exists(_raiz)) Directory.Delete(_raiz, recursive: true);
        }
        catch (Exception ex) { _log.LogWarning("No se pudo limpiar {Raiz}: {E}", _raiz, ex.Message); }
        Directory.CreateDirectory(_raiz);
    }

    private sealed class Sesion
    {
        public required string Carpeta { get; init; }
        public required Process Proceso { get; init; }
        public required double Offset { get; init; }
        public DateTime UltimoUso { get; set; } = DateTime.UtcNow;
    }

    public string CarpetaDe(int tmdbId) => Path.Combine(_raiz, tmdbId.ToString());

    // ¿Hay una sesión viva para esta película en este mismo punto de partida?
    //
    // Importa para el rendimiento, no por comodidad: una lista EVENT hace que
    // el reproductor la vuelva a pedir cada pocos segundos para descubrir
    // segmentos nuevos. Si cada una de esas peticiones repitiera la consulta a
    // la base, el chequeo del montaje rclone y el ffprobe, estaríamos compitiendo
    // con el propio ffmpeg por la unidad de red — que es exactamente lo que hacía
    // que la reproducción se cortara a los ~20 segundos con un 503.
    //
    // Si la sesión existe, el montaje evidentemente responde: no hay nada que
    // verificar.
    public string? ListaSiActiva(int tmdbId, double offsetSegundos)
    {
        if (!_sesiones.TryGetValue(tmdbId, out var s)) return null;
        if (Math.Abs(s.Offset - offsetSegundos) >= 1) return null;
        if (s.Proceso.HasExited) return null;

        s.UltimoUso = DateTime.UtcNow;
        var lista = Path.Combine(s.Carpeta, "playlist.m3u8");
        return File.Exists(lista) ? lista : null;
    }

    // Arranca (o reutiliza) la transcodificación a HLS y espera a que haya
    // segmentos suficientes para que el reproductor no reciba una lista vacía.
    public async Task<string?> PrepararAsync(
        int tmdbId, string archivo, Video.Estrategia estrategia, Video.InfoMedia? info,
        double offsetSegundos, int anchoMaximo, CancellationToken ct)
    {
        // Reutilizar solo si es el MISMO punto de partida: el offset va en el
        // -ss de ffmpeg, así que una sesión con otro offset no sirve.
        if (_sesiones.TryGetValue(tmdbId, out var previa))
        {
            if (Math.Abs(previa.Offset - offsetSegundos) < 1 && !previa.Proceso.HasExited)
            {
                previa.UltimoUso = DateTime.UtcNow;
                return await EsperarListaAsync(previa.Carpeta, ct);
            }
            Cerrar(tmdbId);
        }

        LimitarSesiones();

        var carpeta = CarpetaDe(tmdbId);
        try { if (Directory.Exists(carpeta)) Directory.Delete(carpeta, true); } catch { }
        Directory.CreateDirectory(carpeta);

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpeg,
            Arguments = ConstruirArgumentos(archivo, estrategia, info, offsetSegundos, anchoMaximo, carpeta),
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var proc = Process.Start(psi);
        if (proc is null) return null;

        // Drenar stderr en paralelo: si el pipe se llena, ffmpeg se bloquea y
        // la generación de segmentos se detiene a mitad de película.
        _ = Task.Run(async () =>
        {
            var err = await proc.StandardError.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(err))
                _log.LogWarning("ffmpeg hls ({Id}): {Err}", tmdbId, err.Trim());
        }, CancellationToken.None);

        _sesiones[tmdbId] = new Sesion { Carpeta = carpeta, Proceso = proc, Offset = offsetSegundos };
        _log.LogInformation("HLS {Estrategia} tmdb={Id} desde {Offset}s", estrategia, tmdbId, offsetSegundos);

        return await EsperarListaAsync(carpeta, ct);
    }

    // La lista existe apenas ffmpeg escribe el primer segmento, pero entregarla
    // con uno solo hace que el reproductor se quede sin datos casi de inmediato.
    // Se esperan 2 (~12 s de video): suficiente colchón y arranca antes que con 3.
    //
    // El plazo es generoso porque aquí se absorbe el despertar del montaje
    // rclone: ya no hay un chequeo de accesibilidad previo que lo haga: ffmpeg
    // abre el archivo y de paso despierta la unidad. Si al cabo de este tiempo
    // no hay lista, es que de verdad no responde.
    private static async Task<string?> EsperarListaAsync(string carpeta, CancellationToken ct)
    {
        var lista = Path.Combine(carpeta, "playlist.m3u8");
        var limite = DateTime.UtcNow.AddSeconds(75);

        while (DateTime.UtcNow < limite && !ct.IsCancellationRequested)
        {
            if (File.Exists(lista))
            {
                try
                {
                    var texto = await File.ReadAllTextAsync(lista, ct);
                    if (texto.Split("#EXTINF").Length - 1 >= 2) return lista;
                }
                catch (IOException) { /* ffmpeg está escribiendo; reintentar */ }
            }
            await Task.Delay(300, ct);
        }
        return File.Exists(lista) ? lista : null;
    }

    private static string ConstruirArgumentos(
        string archivo, Video.Estrategia estrategia, Video.InfoMedia? info,
        double offset, int anchoMaximo, string carpeta)
    {
        var ss = offset > 0
            ? $"-ss {offset.ToString("0.###", CultureInfo.InvariantCulture)} "
            : "";

        var hw = estrategia == Video.Estrategia.TranscodeCompleto
            ? "-hwaccel cuda -hwaccel_output_format cuda "
            : "";

        var mapa = "-map 0:v:0 -map 0:a:0? ";

        // -ac 2 (abajo, en cada rama con AAC) no es solo comodidad: los
        // segmentos van en MPEG-TS, que encapsula AAC en ADTS, y ADTS no admite
        // configuraciones de más de 7 canales. Una pista DTS-HD MA 7.1 trae 8 y
        // ffmpeg aborta con "channelConfiguration > 7 is not supported in ADTS".
        // Bajar a estéreo lo resuelve y además es lo correcto para un celular.
        //
        // -err_detect ignore_err + -fflags +discardcorrupt: algunos archivos
        // traen bloques de audio corruptos (visto en un EAC3: "exponent -2 is
        // out-of-range"). Sin esto un puñado de bloques malos aborta toda la
        // reproducción; con esto se descartan y la película sigue.
        var tolerancia = "-err_detect ignore_err -fflags +discardcorrupt ";

        // MPEG-TS (el contenedor de los segmentos) no admite h264 con
        // "Annex B" implícito de MP4: hace falta el bitstream filter. ffmpeg
        // lo inserta solo, pero se deja explícito para que no dependa de la
        // versión.
        var codecs = estrategia switch
        {
            Video.Estrategia.Remux => "-c copy -bsf:v h264_mp4toannexb",
            Video.Estrategia.TranscodeAudio => "-c:v copy -bsf:v h264_mp4toannexb -c:a aac -ac 2 -b:a 192k",
            Video.Estrategia.TranscodeCompleto => VideoGpu(info, anchoMaximo) + " -c:a aac -ac 2 -b:a 192k",
            _ => "-c copy",
        };

        // hls_time 6      : segmentos de ~6 s (recomendación de Apple)
        // hls_list_size 0 : no descartar segmentos viejos; permite retroceder
        // playlist_type event : la lista crece mientras se genera, en vez de
        //                   exigir que el archivo esté completo antes de servir
        var hls = $"-f hls -hls_time 6 -hls_list_size 0 -hls_playlist_type event " +
                  $"-hls_segment_filename \"{Path.Combine(carpeta, "seg%05d.ts")}\" " +
                  $"\"{Path.Combine(carpeta, "playlist.m3u8")}\"";

        return $"-v error {tolerancia}{hw}{ss}-i \"{archivo}\" {mapa}{codecs} {hls}";
    }

    private static string VideoGpu(Video.InfoMedia? info, int anchoMaximo)
    {
        // format=yuv420p es obligatorio con fuentes de 10 bits: h264_nvenc no
        // acepta p010 y ffmpeg crashea si falta.
        var filtro = info is not null && anchoMaximo > 0 && info.Ancho > anchoMaximo
            ? $"-vf scale_cuda={anchoMaximo}:-2:format=yuv420p "
            : "-vf scale_cuda=format=yuv420p ";

        return filtro + "-c:v h264_nvenc -preset p4 -b:v 5M -maxrate 8M -bufsize 10M -g 48";
    }

    // La lista se devuelve como copia en memoria, NO como archivo.
    // Servirla con Results.File toma su tamaño al empezar y lo declara en
    // Content-Length, pero ffmpeg le sigue añadiendo líneas mientras se envía:
    // salen más bytes de los prometidos y Kestrel aborta con
    // "Response Content-Length mismatch". Un archivo que crece necesita una
    // instantánea, no un stream.
    // FileShare.ReadWrite es obligatorio: ffmpeg lo tiene abierto para escribir.
    // Los segmentos de la lista son rutas relativas ("seg_00001.ts") y el
    // navegador NO les copia el ?k= de la lista. Para los aparatos que piden
    // el video sin cookie (PS4) se lo agregamos a cada línea de segmento.
    public static byte[] ConToken(byte[] lista, string? token)
    {
        if (string.IsNullOrEmpty(token)) return lista;
        var k = Uri.EscapeDataString(token);
        var lineas = System.Text.Encoding.UTF8.GetString(lista).Split('\n');
        for (var i = 0; i < lineas.Length; i++)
        {
            var l = lineas[i].TrimEnd('\r');
            if (l.Length > 0 && !l.StartsWith('#'))
                lineas[i] = l + (l.Contains('?') ? "&k=" : "?k=") + k;
        }
        return System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lineas));
    }

    public static async Task<byte[]> LeerListaAsync(string ruta, CancellationToken ct)
    {
        await using var fs = new FileStream(
            ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    // Sanitiza el nombre pedido antes de tocar el disco. Sin esto, un cliente
    // podría pedir "..%2f..%2fappsettings.json" y salirse de la carpeta de
    // segmentos: es un path traversal de manual. Solo se aceptan los nombres
    // que ffmpeg genera.
    public static bool NombreValido(string nombre) =>
        nombre.Length <= 64 &&
        (nombre == "playlist.m3u8" ||
         (nombre.StartsWith("seg") && nombre.EndsWith(".ts") &&
          nombre[3..^3].All(char.IsAsciiDigit)));

    public static string ContentType(string nombre) =>
        nombre.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t";

    // ffmpeg transcodifica la película ENTERA, mire alguien o no: una sesión
    // deja varios GB en disco y lee sin parar de la unidad rclone. Con varias a
    // la vez el montaje se satura y AccesibleAsync empieza a devolver 503
    // (medido: 4 sesiones simultáneas dejaron 1,2 GB y tumbaron las lecturas).
    //
    // Se acota el número de sesiones vivas descartando la menos usada
    // recientemente — la misma evicción LRU que protege al rate limiter de
    // BookDork, aplicada aquí a disco y ancho de banda en vez de a memoria.
    private const int MaxSesiones = 2;

    private void LimitarSesiones()
    {
        while (_sesiones.Count >= MaxSesiones)
        {
            var vieja = _sesiones.OrderBy(p => p.Value.UltimoUso).FirstOrDefault();
            if (vieja.Value is null) return;
            _log.LogInformation("HLS: cerrando sesión {Id} por límite de {Max}", vieja.Key, MaxSesiones);
            Cerrar(vieja.Key);
        }
    }

    public void Cerrar(int tmdbId)
    {
        if (!_sesiones.TryRemove(tmdbId, out var s)) return;
        try { if (!s.Proceso.HasExited) s.Proceso.Kill(entireProcessTree: true); } catch { }
        try { Directory.Delete(s.Carpeta, recursive: true); } catch { }
    }
}
