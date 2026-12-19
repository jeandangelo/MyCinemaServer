# MyCinemaServer

Servidor de streaming personal: lleva mi biblioteca de películas de
[MyCinema](https://github.com/jeandangelo/MyCinema) (app de escritorio) al
navegador del celular, la TV o la PS4, con cuentas para la familia y amigos.

> Proyecto personal en desarrollo, hecho mientras estudio Ingeniería Civil
> Informática. Es de uso privado: se accede desde la red de la casa (y desde
> fuera solo por una red privada con Tailscale), nunca desde internet público.

<!-- Capturas: descomentar cuando estén en docs/capturas/
## Capturas

| Grilla | Ficha | Reproductor |
|--------|-------|-------------|
| ![Grilla](docs/capturas/grilla.png) | ![Ficha](docs/capturas/ficha.png) | ![Reproductor](docs/capturas/player.png) |
-->

## Por qué lo hice

MyCinema funciona en mi PC, pero quería ver las mismas películas desde el
sillón o en otra casa, retomando donde quedé, y que otras personas pudieran
usarla con su propia cuenta sin tocar mis datos.

## Qué hace

- **Streaming al navegador**: MP4 directo; MKV reempaquetado al vuelo con
  ffmpeg (sin recomprimir) y **HLS** para iPhone/Safari.
- **"Continuar viendo" sincronizado** con la app de escritorio.
- **Cuentas**: el dueño entra con su perfil de MyCinema; los invitados crean
  la suya y tienen su propio progreso, reseñas y pedidos.
- **Explorar** el catálogo de TMDB y, como dueño, **agregar** películas
  vinculando archivos de la carpeta.
- **Reseñas** visibles para todos y **pedidos** de películas que faltan.
- **Cortar escenas desde el reproductor web** (botón ✂ o teclas I / O), que
  van al mismo banco de escenas que usa CineReel.
- **Una persona por película a la vez**, con aviso de quién la está viendo.
- **Subtítulos** externos e incrustados, y compatibilidad con el navegador de
  la PS4.

## Con qué está hecho

- **C# / ASP.NET Core 8** (minimal API).
- **SQLite** (`Microsoft.Data.Sqlite`, su única dependencia): lee la base de
  MyCinema según un contrato versionado ([SCHEMA_DB.md](SCHEMA_DB.md)) y
  guarda cuentas y sesiones en una base propia.
- **ffmpeg** para el reempaquetado, HLS y subtítulos.
- **Cliente web en HTML, CSS y JavaScript sin frameworks** (`wwwroot/`).

## Seguridad

- Contraseñas con **PBKDF2**; sesión en cookie `HttpOnly` + `SameSite=Strict`,
  guardada como hash SHA-256 y revocable.
- **Límite de intentos** de login por IP.
- Las rutas de archivo se resuelven dentro de la carpeta de películas
  (**protección contra path traversal**).
- La API key de TMDB vive solo en el servidor y nunca llega al navegador.
- Los textos de usuarios y de TMDB se pintan con `textContent` (**sin XSS**).

## Lo que aprendí

- Cómo funciona el streaming de video en la web: **range requests**,
  contenedores vs códecs y por qué iOS exige HLS.
- Diagnosticar problemas reales de red y almacenamiento (una conexión que
  corrompía datos TLS) y documentar cómo trabajar alrededor de ellos.
- Integrar dos aplicaciones **solo por datos**, con un contrato versionado y
  una frontera clara de qué puede escribir cada una.
- Autenticación hecha a mano, entendiendo cada pieza (hash, sesión, cookie).

---

## Detalle técnico

Servidor de streaming **personal** para la biblioteca de MyCinema: la app WPF
cura la biblioteca en la PC (el curador); este servidor la proyecta al navegador
(el proyeccionista). Integración por **datos**: lee el SQLite de MyCinema según
el contrato [SCHEMA_DB.md](SCHEMA_DB.md). Cero código compartido entre repos.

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
3. En el celular: `http://<ip-de-la-pc>:5089` → iniciar sesión → reproducir.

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
alcance del proyecto.** Ya hay login real, pero Tailscale sigue siendo la
primera capa: sin él nadie llega al puerto.

## Cuentas

- **Dueño (admin):** entra con su perfil de MyCinema y la misma contraseña de
  la app de escritorio. Su progreso es el de la app WPF (se sincroniza).
- **Invitados:** crean su cuenta desde la pantalla de login ("Crear una"). Ven
  toda la biblioteca, con su propio "continuar viendo" y sus vistas.

## API

Todo `/api/*` exige sesión (cookie `mc_sesion`, HttpOnly) salvo `/api/auth/*`.

```
POST /api/auth/register       { username, password } → crea invitado e inicia sesión
POST /api/auth/login          { username, password } (máx. 10 intentos/min por IP)
POST /api/auth/logout
GET  /api/auth/me             usuario de la sesión, o 401
GET  /api/movies              biblioteca, con el estado personal de quien pregunta
GET  /api/movies/{tmdbId}     detalle
GET  /api/continue-watching   con progreso y sin terminar (por usuario)
GET  /api/stream/{tmdbId}     video (MP4 directo con ranges; MKV remux, ?t=segundos)
POST /api/progress            { tmdbId, seconds, watched? } (por usuario)
GET  /api/catalog/list/{tipo} popular | now_playing | top_rated | upcoming (TMDB)
GET  /api/catalog/search?q=   búsqueda en TMDB
GET  /api/catalog/movie/{id}  ficha completa (reparto, tráiler, recomendaciones)
GET  /api/admin/files         videos de PeliculasRoot + vínculo actual + sugerencia (solo admin)
POST /api/admin/link          { path (relativa), tmdbId } → agrega a la biblioteca (solo admin)
POST /api/admin/unlink/{id}   quita el archivo (no lo borra del disco) (solo admin)
GET  /api/reviews/{id}        reseñas de todos para esa película
PUT  /api/reviews/{id}        { rating?, text? } tu reseña (la del dueño va a MyCinema)
DELETE /api/reviews/{id}      borra tu reseña
POST /api/requests            { tmdbId, note? } pedir una película (invitados)
GET  /api/requests            tus pedidos y su estado
GET  /api/requests/{id}       tu pedido de esa película (204 si no hay)
DELETE /api/requests/{id}     cancelar un pedido pendiente
POST /api/playback/{id}/start tomar la película / latido (409 si la ve otra persona)
POST /api/playback/{id}/stop  soltarla al cerrar el reproductor
POST /api/me/avatar           cuerpo = la imagen (JPG/PNG/WebP, máx. 3 MB)
DELETE /api/me/avatar         quitar tu foto
GET  /api/users/{id}/avatar   foto de un usuario (404 = sin foto)
GET  /api/admin/requests      pedidos de todos (solo admin)
POST /api/admin/requests/{n}/reject  rechazar un pedido (solo admin)
```

## Catálogo TMDB (pestaña "Explorar")

Copiar `appsettings.local.example.json` como `appsettings.local.json` y pegar la
API key de TMDB (la misma que usa la app de escritorio). Ese archivo está en
`.gitignore` y `publicar.ps1` lo copia solo a `publish/`. El navegador nunca ve
la key: el servidor consulta TMDB y le devuelve los datos ya resumidos.

Errores señalizados: `404` sin archivo vinculado; `503` si el montaje rclone no
responde (con timeout — nunca un request colgado).
