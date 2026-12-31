# CLAUDE.md — AlmacineServer

> **Nombre (dic-2026):** el proyecto se llamaba **MyCinema**; ahora es **Almacine**
> (almacén + cine). Conservan el nombre viejo A PROPÓSITO, porque cambiarlos
> dejaría datos huérfanos: `MyCinema_Final_v2.db`, `%LOCALAPPDATA%\MyCinema\`,
> `%LOCALAPPDATA%\MyCinemaServer\`, la entropía de `SesionRecordada`, la sección
> `MyCinema` de `appsettings.json` y la tarea programada `MyCinemaServer`.
> No "limpiarlos" sin una migración.

## Qué es este proyecto
Servidor de streaming personal (ASP.NET Core minimal API, .NET 8) que sirve la
biblioteca de **Almacine** (app WPF hermana en `C:\Proyectos\MyCinema`, repo
privado) al navegador del celular/TV en red local. Cliente web estático (HTML +
JS vanilla en `wwwroot/`) servido por el mismo backend. Tercer repo del
ecosistema: Almacine (curador) ⇄ SQLite ⇄ **AlmacineServer** (proyeccionista),
igual que Almacine ⇄ scene_bank JSON ⇄ CineReel (director/montajista).

Documentos clave:
- **`SCHEMA_DB.md`** — contrato de datos con el SQLite de Almacine. Leerlo antes
  de tocar cualquier consulta. Cualquier cambio de esas tablas en Almacine sube
  la versión del contrato y se refleja allí.
- **`SUBTITULOS.md`** — cómo funciona el pipeline de subtítulos y los cuatro
  bugs encontrados el 16-ago-2026. Leerlo antes de tocar `Streaming/Subtitulos.cs`.

## Estado actual
- Fase 1 completada (jul-2026): API mínima + streaming (MP4 directo con range
  requests; MKV remux al vuelo con ffmpeg `-c copy` → fMP4) + cliente web
  (perfiles, grilla, continuar viendo, player con reporte de progreso).
  Verificado end-to-end contra la DB y la unidad rclone reales.
- Pendiente conocido: transcodificación real para códecs incompatibles
  (HEVC/DTS/AVI) — ver TODO en README. Fase 2: Tailscale (documentado, no
  implementado). Internet público: fuera de alcance, siempre.
- **12-dic-2026 — Cuentas (problema C + D, opción 2 de DISENO_MULTIUSUARIO.md)**:
  login y registro reales. Base propia `MyCinemaServer.db` (`Data/ServidorDb.cs`:
  Usuario, Sesion, Progreso). Admin = perfil de Almacine (contraseña verificada
  contra UserProfile, contrato v3); invitado = cuenta creada desde la web, con
  progreso propio que NO toca LocalMovie. Sesión en cookie HttpOnly +
  SameSite=Strict, token guardado como SHA-256, revocable; 10 intentos/min por
  IP en login/registro. Todo `/api/*` exige sesión salvo `/api/auth/*`
  (`Auth/Autenticacion.cs`). `/api/profiles` se eliminó (exponía los nombres).
  (La colisión de dos sesiones HLS de la misma película quedó resuelta el
  14-dic por el bloqueo de "una persona por película".)
- **13-dic-2026 — Catálogo TMDB ("Explorar")**: populares, en cines, mejor
  valoradas, próximamente, búsqueda y ficha de CUALQUIER película (reparto,
  dirección, tráiler, recomendaciones), marcando las que están en la
  biblioteca. `Catalogo/Tmdb.cs` hace de proxy con caché en memoria: la key
  vive solo en `appsettings.local.json` (gitignored, plantilla en
  `appsettings.local.example.json`) y nunca llega al navegador. Sin key, todo
  funciona salvo Explorar (503 con explicación); la ficha de una película de
  la biblioteca cae a reproducir directo.
- **13-dic-2026 — Agregar películas desde la web (contrato v4)**: pestaña
  "Agregar" solo para admin. `Biblioteca/ArchivosLocales.cs` escanea
  `PeliculasRoot` con timeout y deduce título/año del nombre del archivo;
  `/api/admin/link` resuelve la ruta relativa DENTRO de la raíz (anti path
  traversal), toma la metadata de TMDB en el servidor y la escribe en
  LocalMovie en una transacción. `/api/admin/*` responde 403 a invitados.
- **13-dic-2026 — Reseñas y pedidos (contrato v5)**: cada usuario deja nota
  (0.5–5) y reseña en la ficha; las del dueño van a LocalMovie
  (UserRating/ReviewText, se ven en la app WPF), las de invitados a la tabla
  `Resena`. Todas se muestran a todos en la ficha. Los invitados piden
  películas que no están (`Pedido`); el admin los ve en "Agregar" y se marcan
  como cumplidos solos al vincular el archivo de esa película.
- **14-dic-2026 — Cortar escenas desde la web**: botón ✂ en el reproductor
  (1er toque = inicio, 2º = corte; teclas I / O), solo admin. Guarda la
  escena en el banco de escenas de CineReel con el mismo formato que la tecla
  `[O]` de la app WPF (sin etiquetas: se etiqueta en el Etiquetador).
  `Escenas/BancoEscenas.cs` + `POST /api/admin/scenes`. Ver "Fuera del
  SQLite" en `SCHEMA_DB.md`.
- **14-dic-2026 — Una persona por película + fotos de perfil**: decisión de
  Jean: NO se ve la misma película a la vez. `Streaming/Reproducciones.cs`
  (en memoria) registra quién la tiene; el reproductor manda latido cada 15 s
  y se libera sola a los 45 s sin latido. Un segundo usuario recibe 409 con
  nombre e id (en /start, /api/stream y la playlist HLS) y ve un aviso con su
  foto. El mismo usuario en dos aparatos sí puede. Esto también resuelve que
  dos sesiones HLS de la misma película se pisaran. Fotos: `Data/Avatares.cs`,
  archivos en `avatars/` junto a MyCinemaServer.db, tipo validado por bytes
  (JPG/PNG/WebP, 3 MB); el dueño sin foto web usa UserProfile.AvatarPath.
- **14-dic-2026 — PS4 / navegadores viejos**: la PS4 no tiene Tailscale, entra
  por la IP de la LAN. Su navegador es WebKit 605 (2018): `app.js` NO usa `?.`,
  `??` ni `catch {}` sin variable, y rellena `replaceChildren`; en CSS nada de
  `inset`. Además la PS4 pide el `<video>` SIN cookie: `/api/playback/{id}/start`
  devuelve un token `k` (Auth/TokenMedia.cs, HMAC, una película, 8 h) que las
  rutas de video/subtítulos aceptan en `?k=`; la lista HLS se lo agrega a cada
  segmento. `/api/diag` deja en el log lo que el aparato dice poder reproducir.
  La PS4 tampoco dibuja `<track>`: con UA "PlayStation" la página baja el VTT y
  pinta el texto en `#subtitulo-propio` (no se ve en la pantalla completa nativa;
  por eso en la PS4 hay un botón ⛶ que pone en pantalla completa TODO el reproductor).
- **16-ago-2026**: arreglados cuatro bugs de subtítulos (ver `SUBTITULOS.md`).
  De 0 películas con subtítulos se pasó a 9 de 13; las 4 restantes necesitan un
  `.srt` externo y no tienen arreglo por código.

## Entorno: la red corrompe TLS (¡importante!)
Esta máquina sufre **corrupción de datos en TLS**. Aparece con distintos nombres
según la herramienta, pero es el mismo fenómeno:

| Herramienta | Error |
|---|---|
| rclone | `local error: tls: bad record MAC` |
| curl/schannel | `SEC_E_DECRYPT_FAILURE (0x80090330)` |
| .NET / PowerShell | `IOException: error del dispositivo de E/S` |

Consecuencias medidas el 16-ago-2026:
- Las descargas grandes se cortan cada 30-100 MB.
- Leer archivos grandes **a través del montaje `X:`** falla a media lectura.
  Descomprimir un zip de 1,8 GB desde `X:` murió a los 418 MB; copiarlo con
  `Copy-Item` también.
- Una extracción de subtítulos incrustados puede salir **vacía** por una lectura
  corrupta, sin error visible (por eso ahora se validan los cues).

**Regla práctica**: para archivos grandes, nunca el montaje — usar `rclone copy`,
que trae reintentos de bajo nivel y sí completa (`--retries 30
--low-level-retries 30`). El montaje `X:` sirve para streaming (lectura
secuencial), no para transferencias.

## Runbook: agregar una película que llega en .zip
Descomprimir directamente sobre `X:` **no funciona** (ver arriba). El
procedimiento que sí:
```powershell
# 1. bajar el zip con rclone copy, NO por el montaje
rclone copy "mydrive:Peliculas/NOMBRE.zip" "C:\_tmp\" --retries 30 --low-level-retries 30 --stats 60s --stats-one-line
# 2. descomprimir en LOCAL (el acceso aleatorio no cuesta nada aquí)
Expand-Archive "C:\_tmp\NOMBRE.zip" -DestinationPath "C:\_tmp\"
# 3. subir el resultado con rclone copy y verificar el tamaño
rclone copy "C:\_tmp\PELICULA.mp4" "mydrive:Peliculas/" --retries 30 --low-level-retries 30
```
Dejar el `.srt` con el **mismo nombre base** que el video, en la misma carpeta:
es la ruta de subtítulos barata y la única que nunca falla.

## Decisión pendiente: qué es "la biblioteca" (planteada 16-ago-2026)
Hoy conviven **dos definiciones distintas** de biblioteca, y no coinciden:

| Dónde | Criterio | Cuántas |
|---|---|---|
| Almacine WPF (`DatabaseService.GetLibraryAsync`) | `IsWatched == true` | 6 |
| Este servidor (`BibliotecaDb.GetPeliculasAsync`) | `Title != ''` | 18 |
| Cliente web (`wwwroot/app.js`, filtro de la grilla) | `tieneArchivo` | 14 |

Por eso en Almacine aparecen películas **sin archivo enlazado** (hoy: "El día de
la revelación"): su biblioteca es en realidad una lista de vistas.

**Lo que Jean quiere**: una sola biblioteca = las que **tienen archivo enlazado**
(`FilePath != null`), y las vistas como una **lista aparte**. No implementado
todavía; hablado, no decidido en detalle.

Cuando se haga, ojo con esto:
- El cambio grueso es en **Almacine**, no aquí: `GetLibraryAsync()` filtra por
  `IsWatched` y debería filtrar por `FilePath`, más una consulta nueva para vistas.
- Aquí el filtro ya existe pero está en el **cliente** (`app.js`), no en la
  consulta. Conviene subirlo a `GetPeliculasAsync()` para que la API y la UI
  digan lo mismo — hoy la API devuelve 18 y la grilla muestra 14.
- No hay cambio de esquema: `IsWatched` y `FilePath` ya existen. Es semántica de
  consulta, así que probablemente no toca `SCHEMA_DB.md`.

## Arquitectura (una autoridad por decisión)
- `Data/BibliotecaDb.cs` — ÚNICO punto de acceso al SQLite. SELECT explícitos
  de las columnas del contrato (nunca `*`). WAL al arrancar, busy_timeout=5000,
  reintentos ante SQLITE_BUSY.
- `Data/Modelos.cs` — modelos slim de lectura (espejo versionado del contrato).
- `Streaming/Video.cs` — ÚNICA decisión de cómo se sirve un archivo (directo
  vs remux) + chequeo de acceso a la unidad rclone con timeout (patrón
  ArchivoAccesibleAsync de Almacine; duplicación deliberada, no se comparte
  código).
- `Program.cs` — wiring + endpoints.
- `wwwroot/` — cliente. Sin frameworks. `[hidden]{display:none!important}` es
  intencional: los `display:flex` de las pantallas pisan la regla del
  user-agent.
- `Data/ServidorDb.cs` — ÚNICO acceso a la base propia del servidor (cuentas,
  sesiones, progreso de invitados). Esquema propio, fuera del contrato.
- `Auth/` — `Contrasenas` (PBKDF2, mismos parámetros que la app WPF) y
  `Autenticacion` (middleware de sesión, endpoints /api/auth, rate limit).
- `Catalogo/Tmdb.cs` — ÚNICO punto de contacto con TMDB (proxy + caché +
  modelos slim). `Tmdb:BaseUrl` existe solo para probar contra un TMDB falso.
- `Escenas/BancoEscenas.cs` — ÚNICA escritura en el banco de escenas
  (espejo de `AddSceneAsync` de SceneBankService.cs en Almacine).
- `appsettings.json` — TODA ruta/puerto (DbPath, PeliculasRoot, FfmpegPath,
  urls). NUNCA hardcodear.

## Invariantes que no se negocian
1. **Frontera de escritura**: el servidor escribe SOLO progreso
   (POST /api/progress), vínculos de archivo (v4, /api/admin/link|unlink) y
   la reseña del dueño (v5, /api/reviews), todo solo como admin. Ampliarla = subir versión del
   contrato en SCHEMA_DB.md. Fuera del SQLite, el admin además AGREGA
   escenas al banco de CineReel (/api/admin/scenes); nunca edita ni borra.
2. `PasswordHash`/`PasswordSalt` se leen SOLO en `VerificarPerfilAsync`
   (contrato v3) y jamás viajan por la API.
6. Un invitado nunca escribe en la base de Almacine: su progreso, reseñas y
   pedidos van a `MyCinemaServer.db`. No ve la lista ni el progreso del dueño;
   sus reseñas sí (son públicas dentro de la app, en la ficha).
3. Acceso a la unidad rclone SIEMPRE con timeout y 503 claro; nunca un request
   colgado (a VLC en la app WPF le pasaba; aquí no se repite).
4. Remux sin recompresión (`-c copy`). Transcodificar es decisión aparte y
   documentada, no un "mientras tanto".
5. Este repo nace limpio y compartible: nada de API keys ni secretos en git.
   La key de TMDB va en `appsettings.local.json` (ignorado) y jamás se loguea:
   por eso `System.Net.Http.HttpClient` está en Warning (su log Information
   imprime la URL completa, key incluida).
7. Textos que vienen de TMDB o de usuarios se pintan con `textContent` (helper
   `el()` en app.js), nunca con innerHTML.

## Trampa de Minimal API (pasó el 13-dic-2026)
`app.MapGet(ruta, async (HttpContext ctx) => Results.Ok(...))` —lambda async
de UNA expresión con solo `HttpContext`— encaja como `RequestDelegate` y el
resultado se descarta: responde **200 con cuerpo vacío**, sin error. Usar
cuerpo con llaves y `return`, o pedir otro parámetro inyectado.

## Comandos
```powershell
dotnet run          # levanta en http://0.0.0.0:5089 (urls en appsettings.json)
dotnet build
```
Prueba rápida sin navegador:
`curl http://127.0.0.1:5089/api/movies` y
`curl -r 0-1023 http://127.0.0.1:5089/api/stream/<tmdbId>` (espera 206).

## Estilo
Comentarios y commits en español. Commits chicos y descriptivos. Sin
dependencias nuevas sin justificarlas (hoy: solo Microsoft.Data.Sqlite).
Ante cambios de streaming, probar contra la unidad rclone real y desde el
celular, no solo localhost.
