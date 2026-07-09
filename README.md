# MyCinemaServer

Servidor de streaming **personal** para la biblioteca de MyCinema: la app WPF
cura la biblioteca en la PC (el curador); este servidor la proyecta al navegador
del celular/TV en la red local (el proyeccionista). No es un SaaS: el alcance es
uso personal en LAN y, más adelante, Tailscale.

Integración por **datos**: lee el SQLite de MyCinema según el contrato
[SCHEMA_DB.md](SCHEMA_DB.md). Cero código compartido entre repos.

## Quick start

```powershell
# 1. Ajustar rutas si hace falta (DB, ffmpeg, puerto) en appsettings.json
# 2. Correr
dotnet run
# La consola imprime las URLs de acceso, p. ej. http://192.168.1.50:5089
```

Requisitos: .NET 8, ffmpeg en el PATH (build full de gyan.dev), la unidad de
películas montada (X: vía rclone) y la DB de MyCinema existente
(`%LOCALAPPDATA%\MyCinema_Final_v2.db`).

## Acceso desde el celular (misma red)

1. Abrir el puerto en el firewall de Windows (una sola vez, como administrador):

   ```powershell
   netsh advfirewall firewall add rule name="MyCinemaServer" dir=in action=allow protocol=TCP localport=5089
   ```

2. Averiguar la IP de la PC (`ipconfig` → IPv4, o mirar la consola del servidor).
3. En el celular: `http://<ip-de-la-pc>:5089` → elegir perfil → reproducir.

El progreso se sincroniza con la app WPF: lo que empieces en el celular aparece
en "Continuar viendo" de la PC exactamente donde quedó, y viceversa.

## Formatos

| Contenedor | Cómo se sirve | Seek |
|------------|---------------|------|
| MP4 / M4V / MOV / WEBM | Directo, con range requests | Nativo del navegador |
| MKV | Remux al vuelo (ffmpeg `-c copy` → MP4 fragmentado). Sin recompresión: CPU casi nula, calidad idéntica | Solo reanudar desde un punto (`?t=segundos`); la barra no permite saltar libremente |

**TODO (fuera de alcance por ahora): transcodificación real.** Si un archivo
trae códecs que el navegador no decodifica (HEVC/x265, audio DTS, AVI/XviD…),
el remux no alcanza: haría falta recomprimir con ffmpeg (`-c:v libx264 -c:a aac`),
con costo real de CPU. Señales de que hace falta: el stream llega (200) pero el
video queda negro o sin audio. Pendiente también: `ffprobe` para detectar códecs
en vez de confiar en la extensión.

## Acceso remoto (Fase 2 — documentado, NO implementado)

Cuando haga falta ver la biblioteca fuera de casa: **Tailscale** en la PC y en
el celular crea una red privada punto a punto sin abrir puertos al exterior; el
servidor queda accesible en la IP 100.x.x.x de Tailscale con la misma URL.
**Exponer este servidor a internet público queda explícitamente FUERA del
alcance del proyecto** (no hay auth real: el selector de perfil es cosmético).

## API

```
GET  /api/movies              biblioteca (metadata TMDB ya cacheada por MyCinema)
GET  /api/movies/{tmdbId}     detalle
GET  /api/continue-watching   con progreso y sin terminar
GET  /api/stream/{tmdbId}     video (MP4 directo con ranges; MKV remux, ?t=segundos)
POST /api/progress            { tmdbId, seconds, watched? }
GET  /api/profiles            perfiles (jamás viajan hashes de contraseña)
```

Errores señalizados: `404` sin archivo vinculado; `503` si el montaje rclone no
responde (con timeout — nunca un request colgado).
