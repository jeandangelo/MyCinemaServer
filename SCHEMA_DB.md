# SCHEMA_DB.md — Contrato de datos MyCinema ⇄ MyCinemaServer

**Versión del contrato: 5** (dic-2026).

> **Cambios de v4 → v5:** reseñas del dueño desde la web (modo Letterboxd).
> - `GuardarResenaDuenoAsync`: escribe `UserRating` y `ReviewText`. Si la
>   película no existe en LocalMovie, la inserta SIN archivo (`FilePath` NULL)
>   con su metadata de TMDB, como hace `SetRatingAsync` de la app WPF pero sin
>   dejar un stub sin título. No toca archivo, progreso ni marcas.
> - `BorrarResenaDuenoAsync`: `UserRating` y `ReviewText` a NULL.
> - Las reseñas de invitados NO van aquí: viven en `MyCinemaServer.db`.
> - Diferencia conocida con la app WPF: al puntuar allá se sincroniza la
>   metadata al banco de escenas (CineReel); desde la web no.

> **Cambios de v3 → v4:** la frontera de escritura se amplía para que el
> admin agregue películas desde la web (pestaña "Agregar"), igual que
> "vincular archivo" en MovieDetail de la app WPF:
> - `VincularAsync`: si la película (TmdbId) existe, actualiza `FilePath` +
>   `Title`, `ImageUrl`, `Overview`, `Year`, `Rating` (no toca IsWatched,
>   ProgressSeconds, IsWatchlist, UserRating, ReviewText). Si no existe, la
>   inserta con esas columnas, `AddedAt` = ahora (ticks) y el resto en 0.
>   En una transacción: nunca queda un stub sin título.
> - `DesvincularAsync`: `FilePath = ''` (como la app WPF). No borra filas.
> - `Rating` se escribe con punto decimal ("8.3"); la app WPF, según su
>   cultura, puede haber guardado "8,3". Es solo texto para mostrar.
> - Solo usuarios admin (perfiles de MyCinema); un invitado recibe 403.

> **Cambios de v2 → v3:**
> - `UserProfile.PasswordHash` / `PasswordSalt` pasan a **leerse**, solo en
>   `BibliotecaDb.VerificarPerfilAsync`, para verificar el login del dueño con
>   el mismo PBKDF2 que `Core/PasswordHasher.cs`. La comparación ocurre dentro
>   del método: los hashes **nunca** salen de él ni viajan por la API.
> - La frontera de escritura **no cambia**. Las cuentas, sesiones y el progreso
>   de los invitados viven en la base propia del servidor (`MyCinemaServer.db`),
>   que no es parte de este contrato.
> - Los nombres de `UserProfile` quedan reservados: el registro web no permite
>   crear un invitado con el mismo nombre (sin distinguir mayúsculas).

> **Cambios de v1 → v2:**
> - Nueva columna `LocalMovie.LastPlayedAt` (bigint, ticks .NET, nullable). La
>   **crea el servidor** con `ALTER TABLE ... ADD COLUMN` al arrancar, de forma
>   idempotente. Es aditiva: sqlite-net ignora las columnas que no están en su
>   modelo, así que la app WPF sigue funcionando aunque no la conozca.
> - La escribe el servidor en cada `POST /api/progress` (también al marcar como
>   vista). Ordena "continuar viendo" por lo último reproducido, que antes no se
>   podía: `WatchedAt` es el diario de películas terminadas y `AddedAt` es cuándo
>   se agregó a la biblioteca; ninguno responde "¿cuál toqué hace un rato?".
> - `PasswordHash` / `PasswordSalt` **siguen sin leerse** (ver más abajo). Eso
>   cambiará cuando se implemente la autenticación real. Este documento es la fuente de verdad de lo
que el servidor consume del SQLite de MyCinema. Regla espejo de `SCHEMA.md`
(MyCinema ⇄ CineReel): **cualquier cambio de estas tablas/columnas en MyCinema sube
la versión de este contrato y se refleja aquí**. El servidor define sus propios
modelos slim de lectura (`Data/Modelos.cs`) — duplicación acotada y versionada,
integración por DATOS, no por código compartido.

## Ubicación de la base

`%LOCALAPPDATA%\MyCinema_Final_v2.db` (configurable en `appsettings.json →
MyCinema:DbPath`). La crea y la posee la app WPF (sqlite-net-pcl); el servidor
es un lector con una frontera de escritura mínima (ver abajo).

## Convenciones de sqlite-net-pcl (verificadas contra la DB real)

- **Fechas (`bigint`)**: son **ticks de .NET** (100 ns desde 0001-01-01), NO epoch
  Unix. Aplica a `AddedAt`, `WatchedAt`, `CreatedAt`.
- **Booleanos (`integer`)**: 0/1.
- Columnas `varchar` pueden ser NULL (la app inserta stubs sin metadata).

## Tablas consumidas

### LocalMovie (lectura + frontera de escritura)

| Columna         | Tipo SQLite | Uso del servidor                                   |
|-----------------|-------------|----------------------------------------------------|
| TmdbId          | integer     | Clave de negocio (la API rutea por TmdbId, no Id)  |
| Title           | varchar     | Grilla/detalle. NULL ⇒ stub, se excluye            |
| ImageUrl        | varchar     | Póster TMDB ya cacheado por la app                 |
| Overview        | varchar     | Detalle                                            |
| Year            | varchar     | Detalle (texto, no número)                         |
| Rating          | varchar     | Rating TMDB (texto)                                |
| UserRating      | float NULL  | Rating propio 0.5–5.0                              |
| FilePath        | varchar     | Ruta del video (unidad rclone). NULL ⇒ no reproducible |
| ProgressSeconds | float       | "Continuar viendo". **El servidor la ESCRIBE**     |
| IsWatched       | integer     | Vista completa. **El servidor la ESCRIBE**         |
| IsWatchlist     | integer     | Badge "Mi lista"                                   |

Columnas que existen pero el servidor NO consume: `Id` (PK interna), `Genre`,
`IsFavorite`, `IsDownloaded`, `AddedAt`, `ReviewText`.

### WatchEntry (solo lectura)

| Columna   | Tipo SQLite | Uso                                  |
|-----------|-------------|--------------------------------------|
| TmdbId    | integer     | Diario de visualizaciones            |
| WatchedAt | bigint      | Fecha (ticks .NET)                   |

### UserProfile (solo lectura, parcial)

| Columna    | Tipo SQLite | Uso                                        |
|------------|-------------|--------------------------------------------|
| Id           | integer     | Vincula la cuenta admin del servidor (Usuario.PerfilId) |
| Username     | varchar     | Login del dueño (COLLATE NOCASE)            |
| AvatarPath   | varchar     | Avatar (ruta local; puede ser NULL)         |
| PasswordHash | varchar     | **Solo** en `VerificarPerfilAsync` (v3)     |
| PasswordSalt | varchar     | **Solo** en `VerificarPerfilAsync` (v3)     |

**`PasswordHash` y `PasswordSalt` JAMÁS viajan por la API** ni salen de
`VerificarPerfilAsync`: se comparan ahí, en tiempo fijo, y solo se devuelve el
perfil si la contraseña coincide.

Tablas ignoradas por completo: `SceneMarker` (legado), `sqlite_sequence`.

## Frontera de escritura (regla dura)

El servidor escribe **únicamente**:
- `LocalMovie.ProgressSeconds`, `IsWatched` y `LastPlayedAt`, vía
  `POST /api/progress` (solo el admin; el progreso de invitados va a la base
  propia del servidor).
- Desde v4, vínculo de archivo + metadata TMDB (ver cambios v3 → v4), vía
  `POST /api/admin/link` y `/api/admin/unlink/{tmdbId}`.
- Desde v5, `UserRating`/`ReviewText` del dueño, vía `PUT|DELETE /api/reviews/{tmdbId}`.
Todo lo demás es lectura. Cualquier escritura nueva = subir la versión del
contrato y documentarla aquí.

Única excepción de esquema: el `ALTER TABLE` idempotente que añade
`LastPlayedAt` al arrancar (`AsegurarEsquemaAsync`). Se implementa intentando
la operación y capturando el error de columna duplicada, en vez de consultar
antes si existe: consultar y luego actuar son dos pasos donde debería haber uno.

## Fuera del SQLite: banco de escenas (dic-2026)

Desde el 14-dic-2026 el admin puede **cortar escenas** desde el reproductor
web (botón ✂ o teclas I / O), igual que `[I]`/`[O]` en el player WPF. Eso NO
toca este SQLite, así que no sube la versión de este contrato: escribe en el
**banco de escenas de CineReel** (`scenes/<tmdbId>.json` + `movies.json`),
cuyo contrato es `SCHEMA.md` del repo CineReel (schema_version 2).

- Ruta: la misma que usa la app, leída de `%LOCALAPPDATA%\MyCinema\settings.json`
  (`scene_bank`); default `C:\CineReel\scene_bank`. `MyCinema:SceneBankPath`
  en appsettings la pisa si hace falta.
- Solo AGREGA escenas (`Escenas/BancoEscenas.cs`): tags vacíos, `source:
  "manual"`, id `<tmdb>-NN` (máximo + 1). Nunca edita ni borra escenas
  existentes; el resto del archivo se conserva tal cual. Etiquetar, editar y
  borrar siguen siendo de la app WPF.
- Lee de LocalMovie solo `Title`, `Year`, `UserRating`, `FilePath`; el
  director sale de TMDB. `watchings` no se toca (lo empuja la app WPF desde
  WatchEntry al puntuar o marcar como vista).
- Si el formato del banco cambia en `SceneBankService.cs`/`SCHEMA.md`, hay que
  replicarlo en `BancoEscenas.cs`.

## Nota de diagnóstico: cómo NO verificar esta base (ago-2026)

Al implementar `LastPlayedAt` pareció que el servidor y un proceso externo leían
valores distintos del mismo archivo: el servidor escribía `ProgressSeconds =
120.5` y lo devolvía por su API, mientras una lectura externa del `.db` seguía
mostrando el valor anterior y no veía la columna nueva.

**No había tal problema.** Verificado a mano: el progreso se sincroniza en ambos
sentidos entre la app WPF y el celular, que es lo que el contrato promete. La
lectura externa era la que estaba equivocada.

Queda como advertencia práctica: **inspeccionar este SQLite desde fuera mientras
el servidor lo tiene abierto en WAL no da una vista fiable.** Para comprobar el
estado real hay que preguntárselo al servidor (`GET /api/movies/{tmdbId}`) o
abrir la app WPF — no leer el archivo por un tercer camino.

## Concurrencia (la app WPF y el servidor conviven)

- Al arrancar, el servidor ejecuta `PRAGMA journal_mode=WAL`. WAL **persiste en
  el archivo** (verificado: la DB nacía en `delete`), así que beneficia también
  a la app WPF sin tocarla: lectores no bloquean al escritor y viceversa.
- Toda conexión abre con `PRAGMA busy_timeout=5000` y las operaciones reintentan
  ante `SQLITE_BUSY`/`SQLITE_LOCKED` (3 intentos con espera creciente).
