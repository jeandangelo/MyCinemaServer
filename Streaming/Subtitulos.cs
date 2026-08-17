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

    // Extracciones en curso, para no lanzar dos veces la misma sobre un archivo
    // de varios GB si el reproductor reintenta.
    private readonly ConcurrentDictionary<string, bool> _extrayendo = new();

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
        {
            if (cacheado is null)
                return null;                       // se comprobó que no hay: definitivo

            if (File.Exists(cacheado))
                return cacheado;

            // El .vtt estaba cacheado pero ya no está en disco. Pasa de verdad:
            // Storage Sense vacía el TEMP cuando falta espacio. Se olvida la
            // entrada y se regenera, en lugar de servir una ruta muerta.
            _resultados.TryRemove(archivo, out _);
        }

        var destino = Path.Combine(_cache, NombreCache(archivo));
        if (File.Exists(destino))
        {
            _resultados[archivo] = destino;
            return destino;
        }

        var (resultado, definitivo) = await GenerarAsync(archivo, destino, ct);

        // El "no hay subtítulos" solo se recuerda cuando es DEFINITIVO (la
        // película no tiene ninguna pista utilizable). Un fallo pasajero
        // —contención con rclone, caché recién borrada, extracción en curso— no
        // debe condenar a la película hasta el próximo reinicio del servidor.
        if (resultado is not null || definitivo)
            _resultados[archivo] = resultado;

        return resultado;
    }

    // Devuelve la ruta del .vtt y si el resultado es DEFINITIVO. "Definitivo"
    // significa que se comprobó que esta película no tiene subtítulos utilizables
    // y no hace falta volver a mirar; lo contrario (fallo o extracción en curso)
    // debe reintentarse en la siguiente petición.
    private async Task<(string? ruta, bool definitivo)> GenerarAsync(
        string archivo, string destino, CancellationToken ct)
    {
        // 1. Externo junto al video. Se busca en la MISMA carpeta que el
        //    archivo, así funciona tanto con las películas sueltas como con las
        //    que viven en su propia carpeta (Sombre/Sombre.mp4 + Sombre.srt).
        var externo = BuscarExterno(archivo);
        if (externo is not null)
        {
            _log.LogInformation("Subtítulos: externo {Sub}", Path.GetFileName(externo));

            // La codificación se DETECTA, no se adivina por ensayo y error.
            //
            // Los .srt en español rara vez vienen en UTF-8, y ffmpeg lo asume.
            // Con un archivo Windows-1252 pasa una de dos cosas, y la segunda
            // es la peligrosa:
            //   * A veces aborta con "Invalid UTF-8 in decoded subtitles text"
            //     (ruidoso, fácil de detectar).
            //   * Otras veces sale con código 0 y DESCARTA EN SILENCIO cada
            //     línea con una tilde. El archivo resultante es válido, más
            //     corto, y sin ningún indicio de que falte medio diálogo.
            //     Visto en Exotica: 19 KB con cero acentos frente a un .srt de
            //     70 KB. Un fallo que aparenta éxito.
            //
            // Por eso se comprueba primero si los bytes son UTF-8 válido y se
            // le dice a ffmpeg la codificación correcta desde el principio.
            var charenc = EsUtf8Valido(externo) ? "" : "-sub_charenc CP1252 ";
            var origenCues = ContarCues(externo);
            var convertido = await ConvertirAsync($"{charenc}-i \"{externo}\"", destino, ct, origenCues);

            // Hay un .srt al lado: si la conversión falló es un problema puntual
            // (codificación rara, unidad ocupada), no una ausencia de subtítulos.
            // Se reintenta en la próxima petición.
            return (convertido, definitivo: false);
        }

        // 2. Pista de texto incrustada. Se extrae EN SEGUNDO PLANO y se
        //    responde que todavía no hay.
        //
        //    Extraer de un MKV obliga a recorrer el archivo entero (las pistas
        //    van entrelazadas con el video), y sobre la unidad rclone eso son
        //    minutos leyendo desde Drive. Hacerlo dentro de la petición
        //    bloqueaba al cliente Y, peor, competía por la unidad con el ffmpeg
        //    que estaba generando los segmentos de la propia película: el
        //    reproductor se quedaba sin datos y moría con MEDIA_ERR_SRC_NOT_
        //    SUPPORTED. Es decir, pedir los subtítulos rompía la reproducción.
        //
        //    Con esto, la primera vez la película se ve sin subtítulos y la
        //    siguiente ya los tiene. Degradar una función secundaria es
        //    preferible a tumbar la principal.
        var indice = await BuscarPistaTextoAsync(archivo, ct);
        if (indice is not null)
        {
            if (_extrayendo.TryAdd(archivo, true))
            {
                _log.LogInformation("Subtítulos: extrayendo la pista #{I} de {Archivo} en segundo plano",
                                    indice, Path.GetFileName(archivo));
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var r = await ConvertirAsync($"-i \"{archivo}\" -map 0:{indice}", destino,
                                                     CancellationToken.None);
                        _resultados[archivo] = r;
                        _log.LogInformation("Subtítulos: {Archivo} {Estado}", Path.GetFileName(archivo),
                                            r is not null ? "listos para la próxima reproducción" : "no se pudieron extraer");
                    }
                    finally { _extrayendo.TryRemove(archivo, out _); }
                }, CancellationToken.None);
            }
            // Esta vez no hay, pero SÍ existe la pista: no es definitivo.
            return (null, definitivo: false);
        }

        _log.LogInformation("Subtítulos: {Archivo} no tiene ninguno utilizable", Path.GetFileName(archivo));
        return (null, definitivo: true);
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

    // Devuelve el índice ABSOLUTO de la pista de subtítulo de texto preferida.
    // Se usa el índice absoluto y no "0:s:0" porque la primera pista de
    // subtítulo puede ser de imagen (Oldboy tiene dos subrip y una PGS; Fearless
    // solo PGS) y entonces la conversión fallaría.
    //
    // Entre las de texto se prefiere el ESPAÑOL. Sin esto se tomaba la primera
    // sin mirar el idioma, y como los MKV suelen traer varias, Oldboy servía
    // subtítulos en italiano e Ichi the Killer en inglés.
    private static readonly string[] IdiomasPreferidos = { "spa", "es", "esp", "castellano" };

    private async Task<int?> BuscarPistaTextoAsync(string archivo, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffprobe,
            Arguments = "-v error -select_streams s " +
                        "-show_entries stream=index,codec_name:stream_tags=language " +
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

            int? primeraDeTexto = null;

            foreach (var s in streams.EnumerateArray())
            {
                var codec = s.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "";
                if (!CodecsTexto.Contains(codec)) continue;
                if (!s.TryGetProperty("index", out var i)) continue;

                var indice = i.GetInt32();
                primeraDeTexto ??= indice;

                var idioma = s.TryGetProperty("tags", out var tags)
                             && tags.TryGetProperty("language", out var l)
                    ? (l.GetString() ?? "").ToLowerInvariant()
                    : "";

                if (IdiomasPreferidos.Contains(idioma))
                {
                    _log.LogInformation("Subtítulos: pista #{I} en '{Idioma}' de {Archivo}",
                                        indice, idioma, Path.GetFileName(archivo));
                    return indice;
                }
            }

            // Sin española: se usa la primera de texto, que es mejor que nada.
            return primeraDeTexto;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Subtítulos: ffprobe falló en {Archivo}: {E}", Path.GetFileName(archivo), ex.Message);
        }
        return null;
    }

    // Se escribe a un temporal y solo se mueve al destino si la conversión
    // terminó bien. Antes se escribía directo sobre el destino: cuando ffmpeg
    // fallaba a media conversión —el caso del .srt en Windows-1252— quedaba un
    // archivo PARCIAL en la caché, y la siguiente petición lo encontraba y lo
    // servía como si estuviera completo. Un fallo que se disfraza de éxito.
    // ¿Los bytes del archivo son UTF-8 válido? Es determinista: UTF-8 tiene
    // una estructura estricta y una secuencia de Latin-1 con tildes casi nunca
    // la respeta. Un .srt son decenas de KB, así que leerlo entero no cuesta.
    private static bool EsUtf8Valido(string ruta)
    {
        try
        {
            var bytes = File.ReadAllBytes(ruta);
            var estricto = new System.Text.UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            estricto.GetString(bytes);
            return true;
        }
        catch (System.Text.DecoderFallbackException) { return false; }
        catch { return true; }   // ilegible por otra razón: que lo intente ffmpeg
    }

    // Número de subtítulos del archivo, contando las marcas de tiempo. Sirve
    // para comprobar después que la conversión no perdió la mitad por el camino.
    private static int ContarCues(string ruta)
    {
        try
        {
            var texto = File.ReadAllText(ruta, System.Text.Encoding.Latin1);
            return texto.Split("-->").Length - 1;
        }
        catch { return 0; }
    }

    private async Task<string?> ConvertirAsync(string entrada, string destino,
                                               CancellationToken ct, int cuesEsperados = 0)
    {
        var temporal = destino + ".tmp";

        // El directorio se recrea AQUÍ, no solo en el constructor.
        //
        // Vive bajo %TEMP%, y Windows Storage Sense —activo por defecto con
        // cadencia "cuando falta espacio en disco"— lo borra sin avisar. Cuando
        // eso pasaba, el servidor seguía corriendo con la ruta apuntando a un
        // directorio inexistente y TODAS las conversiones fallaban en silencio:
        // ninguna película volvía a tener subtítulos hasta reiniciar el proceso.
        // Diagnosticado el 16-ago-2026 tras un reporte de "no hay subtítulos en
        // ninguna película" que parecía un problema de red remota y no lo era.
        Directory.CreateDirectory(_cache);

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpeg,
            // "-f webvtt" explícito, no deducido del nombre: el destino termina
            // en .tmp (escritura atómica) y ffmpeg elige el formato de salida
            // por la extensión, así que se negaba con "Unable to choose an
            // output format for ...vtt.tmp". Declarar el formato es correcto
            // aquí y además no depende de cómo se llame el archivo.
            Arguments = $"-v error -y {entrada} -c:s webvtt -f webvtt \"{temporal}\"",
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

            if (proc.ExitCode == 0 && File.Exists(temporal) && new FileInfo(temporal).Length > 0)
            {
                // El código de salida NO alcanza como prueba de éxito: ffmpeg
                // puede terminar en 0 habiendo descartado cues en silencio.
                var salieron = ContarCues(temporal);

                // Un .vtt SIN NINGÚN cue es solo la cabecera "WEBVTT" (7 bytes) y
                // no sirve para nada, pero pasaba el filtro de "Length > 0" y se
                // cacheaba como bueno: el reproductor mostraba la pista activada
                // y no aparecía ni una línea. Le pasaba a Oldboy. Esta comprobación
                // se hace SIEMPRE, también al extraer pistas incrustadas, que era
                // justo el camino que no la tenía (llegaba con cuesEsperados = 0).
                if (salieron == 0)
                {
                    _log.LogWarning("Subtítulos: la conversión salió vacía (0 cues); se descarta");
                    return null;
                }

                // Con origen conocido, además se comprueba que salieran
                // aproximadamente los mismos que entraron.
                if (cuesEsperados > 0 && salieron < cuesEsperados * 0.9)
                {
                    _log.LogWarning(
                        "Subtítulos: se perdieron cues en la conversión ({Salieron} de {Esperados}); se descarta",
                        salieron, cuesEsperados);
                    return null;
                }

                File.Move(temporal, destino, overwrite: true);
                return destino;
            }

            _log.LogWarning("Subtítulos: la conversión falló ({Codigo}): {Err}",
                proc.ExitCode, err.Split('\n').FirstOrDefault()?.Trim());
        }
        catch (Exception ex)
        {
            _log.LogWarning("Subtítulos: error convirtiendo: {E}", ex.Message);
        }
        finally
        {
            try { if (File.Exists(temporal)) File.Delete(temporal); } catch { }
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
