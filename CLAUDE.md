# CLAUDE.md — MyCinemaServer

## Qué es este proyecto
Servidor de streaming personal (ASP.NET Core minimal API, .NET 8) que sirve la
biblioteca de **MyCinema** (app WPF hermana en `C:\Proyectos\MyCinema`, repo
privado) al navegador del celular/TV en red local. Cliente web estático (HTML +
JS vanilla en `wwwroot/`) servido por el mismo backend. Tercer repo del
ecosistema: MyCinema (curador) ⇄ SQLite ⇄ **MyCinemaServer** (proyeccionista),
igual que MyCinema ⇄ scene_bank JSON ⇄ CineReel (director/montajista).

Documento clave: **`SCHEMA_DB.md`** — contrato de datos con el SQLite de
MyCinema. Leerlo antes de tocar cualquier consulta. Cualquier cambio de esas
tablas en MyCinema sube la versión del contrato y se refleja allí.

## Estado actual
- Fase 1 completada (jul-2026): API mínima + streaming (MP4 directo con range
  requests; MKV remux al vuelo con ffmpeg `-c copy` → fMP4) + cliente web
  (perfiles, grilla, continuar viendo, player con reporte de progreso).
  Verificado end-to-end contra la DB y la unidad rclone reales.
- Pendiente conocido: transcodificación real para códecs incompatibles
  (HEVC/DTS/AVI) — ver TODO en README. Fase 2: Tailscale (documentado, no
  implementado). Internet público: fuera de alcance, siempre.

## Arquitectura (una autoridad por decisión)
- `Data/BibliotecaDb.cs` — ÚNICO punto de acceso al SQLite. SELECT explícitos
  de las columnas del contrato (nunca `*`). WAL al arrancar, busy_timeout=5000,
  reintentos ante SQLITE_BUSY.
- `Data/Modelos.cs` — modelos slim de lectura (espejo versionado del contrato).
- `Streaming/Video.cs` — ÚNICA decisión de cómo se sirve un archivo (directo
  vs remux) + chequeo de acceso a la unidad rclone con timeout (patrón
  ArchivoAccesibleAsync de MyCinema; duplicación deliberada, no se comparte
  código).
- `Program.cs` — wiring + endpoints.
- `wwwroot/` — cliente. Sin frameworks. `[hidden]{display:none!important}` es
  intencional: los `display:flex` de las pantallas pisan la regla del
  user-agent.
- `appsettings.json` — TODA ruta/puerto (DbPath, PeliculasRoot, FfmpegPath,
  urls). NUNCA hardcodear.

## Invariantes que no se negocian
1. **Frontera de escritura**: el servidor escribe SOLO
   `LocalMovie.ProgressSeconds` e `IsWatched` (POST /api/progress). Todo lo
   demás es lectura. Ampliarla = subir versión del contrato en SCHEMA_DB.md.
2. `PasswordHash`/`PasswordSalt` jamás se leen ni viajan por la API.
3. Acceso a la unidad rclone SIEMPRE con timeout y 503 claro; nunca un request
   colgado (a VLC en la app WPF le pasaba; aquí no se repite).
4. Remux sin recompresión (`-c copy`). Transcodificar es decisión aparte y
   documentada, no un "mientras tanto".
5. Este repo nace limpio y compartible: nada de API keys ni secretos (la de
   TMDB vive solo en MyCinema, en config local).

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
