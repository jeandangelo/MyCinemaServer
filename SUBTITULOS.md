# Subtítulos — cómo funcionan y qué se rompió

Documenta la investigación del **16-ago-2026**, que empezó con un reporte de
"probé el servidor desde otra red y ninguna película tenía subtítulos" y terminó
sin ser un problema de red.

## El pipeline

Los navegadores **no entienden `.srt`**. El `<track>` de un `<video>` solo acepta
WebVTT, así que aunque el `.srt` esté junto a la película hay que convertirlo y
servirlo por HTTP. Eso hace `Streaming/Subtitulos.cs`, con tres orígenes en orden
de coste:

| Origen | Coste | Notas |
|---|---|---|
| `.srt`/`.vtt`/`.ass` junto al video | Barato: leer unos KB | La vía que funciona bien |
| Pista de **texto** incrustada (subrip, ass, mov_text) | Caro: recorrer el MKV entero | Se extrae en segundo plano y se cachea |
| Pista de **imagen** (hdmv_pgs, dvd_subtitle) | Imposible | Son mapas de bits; harían falta OCR. Se ignoran a propósito |

El resultado se cachea como `.vtt` en `%TEMP%\MyCinemaServer\subs\`, con nombre
derivado del SHA-256 de la ruta original.

## Los cuatro bugs encontrados (arreglados el 16-ago-2026)

### 1. El directorio de caché solo se creaba al arrancar — CAUSA RAÍZ

`Directory.CreateDirectory(_cache)` vivía únicamente en el constructor. El
directorio cuelga de `%TEMP%`, y **Windows Storage Sense está activo por defecto
con cadencia "cuando falta espacio en disco"** y borra archivos temporales.

Cuando eso ocurría, el servidor seguía corriendo apuntando a un directorio
inexistente y **todas** las conversiones fallaban al escribir, en silencio. Desde
ese instante ninguna película volvía a tener subtítulos hasta reiniciar el
proceso — en cualquier red, local o remota.

Así se descubrió: el disco C: llegó a 0,9 GB libres, Storage Sense se disparó, y
el reporte de "no hay subtítulos en Renca" era en realidad este fallo global.

**Arreglo**: crear el directorio antes de cada escritura, no solo al arrancar.

### 2. Los resultados negativos se cacheaban para siempre

`_resultados[archivo] = resultado` guardaba también los `null`. Un fallo pasajero
—contención con rclone, caché recién borrada, extracción todavía en curso—
condenaba a esa película hasta el próximo reinicio del servidor.

**Arreglo**: `GenerarAsync` devuelve `(ruta, definitivo)`. Solo se recuerda el
"no hay" cuando se comprobó que la película no tiene ninguna pista utilizable.

### 3. Un `.vtt` vacío se servía como éxito

La ruta de subtítulos **externos** validaba que la conversión no perdiera cues,
pero la de pistas **incrustadas** llamaba con `cuesEsperados = 0` y se saltaba la
comprobación. Un `.vtt` de 7 bytes —solo la cabecera `WEBVTT`, cero diálogos—
pasaba el filtro de `Length > 0`, se cacheaba como bueno y se servía con 200 OK.
El reproductor mostraba la pista activada y no aparecía ni una línea.

Le pasaba a **Oldboy**.

**Arreglo**: rechazar siempre una conversión con 0 cues, venga de donde venga.

### 4. No se miraba el idioma de la pista

`BuscarPistaTextoAsync` devolvía la primera pista de texto sin más. Como los MKV
suelen traer varias, **Oldboy** servía subtítulos en italiano e **Ichi the
Killer** en inglés.

**Arreglo**: preferir `spa`/`es`/`esp`/`castellano`; si no hay, la primera de
texto, que es mejor que nada.

## Estado de la biblioteca (16-ago-2026)

Con archivo vinculado: 13 películas.

**Con subtítulos (9)**: Donnie Darko, Exótica, Hero, Ichi the Killer, Lake Mungo,
Mulholland Drive, Nadie está a salvo de Sam, Sin techo ni ley, Sombre.

**Sin subtítulos (4)** — y cada una por una razón legítima:

| Película | Qué tiene | Qué haría falta |
|---|---|---|
| Ciudad de Dios | ninguna pista, ningún `.srt` | Bajar un `.srt` |
| La ballena | ninguna pista, ningún `.srt` | Bajar un `.srt` |
| Fearless | solo PGS (imagen) en eng/chi | Bajar un `.srt`; el PGS es inconvertible |
| Oldboy | subrip en **italiano** ×2 + PGS eng | Bajar un `.srt` en español |

La solución para las cuatro es la misma y es trivial: dejar un `.srt` con el
**mismo nombre base** que el archivo de video, en su misma carpeta. Esa es la
ruta barata y la que mejor funciona.

## Cómo diagnosticar esto en el futuro

```powershell
# 1. ¿El servidor entrega subtítulos? (esto aísla servidor de cliente)
$p = Invoke-RestMethod "http://127.0.0.1:5089/api/movies"
foreach ($m in ($p | Where-Object { $_.tieneArchivo })) {
  try { $r = Invoke-WebRequest "http://127.0.0.1:5089/api/subtitles/$($m.tmdbId)" -UseBasicParsing -TimeoutSec 90
        "{0,-32} OK {1} bytes" -f $m.title, $r.Content.Length }
  catch { "{0,-32} 404" -f $m.title }
}

# 2. ¿Qué tiene el archivo realmente dentro?
ffprobe -v error -select_streams s -show_entries "stream=index,codec_name:stream_tags=language" -of json "X:\Peliculas\LaPelicula.mkv"

# 3. ¿Existe el directorio de caché? (si no, Storage Sense se lo llevó)
Test-Path "$env:TEMP\MyCinemaServer\subs"
```

Si el paso 1 da OK y en el navegador igual no se ven, entonces sí es del cliente
— y ahí el sospechoso es que en reproducción **HLS nativa** (iOS Safari) los
`<track>` cargados de lado no siempre se muestran, porque el reproductor nativo
espera las pistas declaradas en el manifiesto (`#EXT-X-MEDIA:TYPE=SUBTITLES`).
Nuestro manifiesto lo genera ffmpeg y **no** declara subtítulos. No se llegó a
verificar porque el fallo era el del servidor; queda anotado como siguiente
hipótesis si reaparece solo en iOS.
