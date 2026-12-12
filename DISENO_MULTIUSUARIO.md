# Diseño — MyCinemaServer multiusuario y acceso remoto

**Versión:** borrador 1 · agosto 2026
**Objetivo:** que la biblioteca sea accesible desde cualquier lugar, por el dueño y por
personas de confianza, sin exponer nada a internet público y sin que se pisen entre sí.

---

## 1. Estado actual (lo que ya funciona)

- Servidor ASP.NET Core (Minimal API) que lee el SQLite de MyCinema según
  [SCHEMA_DB.md](SCHEMA_DB.md), con WAL activo para convivir con la app WPF.
- Streaming: MP4 directo con range requests; MKV con remux al vuelo (`-c copy`).
- Cliente web estático en `wwwroot`.
- Resiliencia ante el montaje rclone caído: timeout + 503 explicativo.
- **Arranque manual:** hoy se levantan a mano, en dos terminales, el montaje rclone y
  el servidor. Sin eso desde el celular no se ve nada.
- **Sin autenticación:** el selector de perfil es cosmético (declarado en el README).
- **Solo LAN.**

---

## 2. El objetivo se descompone en cinco problemas

| | Problema | Estado hoy |
|---|---|---|
| **A** | Disponibilidad: el servidor arriba sin intervención | Manual, en dos terminales |
| **B** | Alcance: llegar desde fuera de la LAN | No existe |
| **C** | Identidad: saber quién entra | Cosmético |
| **D** | Aislamiento: que cada uno tenga su progreso | **Roto por diseño** (ver 2.1) |
| **E** | Compatibilidad: que la película reproduzca | Falla con códecs no soportados |

### 2.1 El hallazgo que ordena el diseño

`ProgressSeconds` e `IsWatched` son columnas de **`LocalMovie`** — de la película, no
del par (perfil, película). No existe `ProfileId` en ninguna parte del progreso.

Consecuencia: **en cuanto entra una segunda persona, su progreso sobrescribe el del
dueño.** Un invitado que ve 40 minutos de *Oldboy* mueve tu "continuar viendo" al
minuto 40, y si la marca como vista, te queda vista a ti.

Multiusuario no es "agregar un login": exige cambiar dónde vive el progreso. Es la
pieza más cara del proyecto y la que decide el resto.

---

## 3. Decisiones tomadas

### D1 — Acceso remoto: Tailscale con nodo compartido

Se descartaron:

| Opción | Motivo del descarte |
|---|---|
| Abrir puerto en el router | Expone el servidor a internet; además el ISP probablemente usa **CGNAT** y no habría IP pública real |
| Tailscale Funnel | Publica el servicio en internet y releva el video por infraestructura ajena: mala idea para streaming |
| Cloudflare Tunnel | Requiere dominio propio (rompe el presupuesto $0) y su plan gratuito desaconseja proxear video |

**Elegido:** cada dispositivo instala Tailscale (VPN de malla sobre WireGuard) y obtiene
una IP `100.x`. Para invitados se usa **compartición de nodo**: se comparte *solo esta
máquina*, no la red completa, y se revoca por persona en un clic.

Ventajas: $0, cero puertos abiertos, atraviesa CGNAT, cifrado extremo a extremo,
revocable individualmente.
Costo: el invitado instala una app y crea una cuenta gratuita.

### D2 — Permisos del invitado: catálogo completo, progreso propio

Un invitado ve toda la biblioteca, pero su "continuar viendo", sus películas vistas y su
lista son suyas y no tocan las del dueño. Es el modelo de perfiles de Netflix.

Esto **obliga** a resolver el problema D. No hay atajo.

### D3 — Tailscale no reemplaza la autenticación

Son capas distintas y ambas son necesarias:

- **Tailscale** responde *quién puede llegar* al servidor (control de red).
- **El login** responde *quién es* una vez adentro (identidad).

Aunque la red fuera perfectamente confiable, sin identidad el servidor no sabe en qué
perfil guardar el progreso. Es **defensa en profundidad**: dos capas independientes, y
ninguna sobra.

---

## 4. Diseño por componente

### A — Disponibilidad

Dos procesos deben estar arriba: el montaje rclone y el servidor.

**Punto a favor que ya existe:** el orden de arranque no importa. `Video.AccesibleAsync`
ya tolera el montaje ausente y responde 503 con explicación, así que el servidor puede
arrancar antes que rclone sin romperse. Eso es la resiliencia que ya está escrita,
pagando dividendos.

Decisiones a tomar:
- **Montar en carpeta, no en letra.** En Windows las letras de unidad son por sesión: si
  rclone corre como servicio bajo otra cuenta, `X:` no existe para el servidor. Montar
  en una ruta NTFS vacía (p. ej. `C:\Peliculas`) elimina el problema. Implica actualizar
  `FilePath` en la base — hay que evaluar si conviene o si es mejor mantener `X:` y
  correr ambos en la misma sesión de usuario.
- **Publicar el servidor**, no `dotnet run`: `dotnet publish -c Release` genera un
  ejecutable que arranca más rápido y no depende del SDK.
- **Tareas programadas** al inicio, o servicios con NSSM.
- **Energía:** si el PC suspende, nada de esto sirve. Hay que desactivar la suspensión
  (o evaluar Wake-on-LAN, bastante más complejo).

### B — Alcance

- Tailscale en PC y celular. El servidor ya escucha en `0.0.0.0:5089`, así que
  responderá en la interfaz `100.x` sin cambios de código.
- **HTTP plano es aceptable dentro del tailnet**: WireGuard ya cifra todo el tráfico
  extremo a extremo. TLS aquí sería cifrado sobre cifrado. (Sí haría falta si algún día
  se expone fuera del tailnet, o si el navegador exige contexto seguro para alguna API.)
- **MagicDNS** da un nombre estable tipo `mi-pc.tailnet.ts.net`, que resuelve el mismo
  problema que hoy resuelve `.local` en la LAN pero desde cualquier parte.
- Cambio menor de código: el anuncio de URLs en consola debería incluir también la IP y
  el nombre de Tailscale, no solo la LAN.
- **ACLs de Tailscale** para que los invitados compartidos alcancen únicamente el puerto
  5089 y nada más de la máquina.

### C — Identidad

**Lo mejor de todo: el trabajo criptográfico ya está hecho.** `UserProfile` en la base
de MyCinema ya guarda `PasswordHash` y `PasswordSalt` generados con PBKDF2
(SHA256, 100.000 iteraciones, salt de 16 bytes, hash de 32, en base64) por
`Core/PasswordHasher.cs` de la app WPF.

El servidor solo tiene que **verificar** con exactamente los mismos parámetros. No hay
que inventar nada ni migrar contraseñas.

⚠️ Esto **cambia el contrato**: `SCHEMA_DB.md` dice hoy que `PasswordHash` y
`PasswordSalt` *jamás* se leen. Pasa a ser lectura permitida → **contrato versión 2**.
Los hashes siguen sin viajar nunca por la API; solo se comparan en el servidor.

Diseño del login:
- `POST /api/auth/login {username, password}` → verifica → emite sesión.
- Sesión en **cookie `HttpOnly` + `SameSite=Strict`**, no en `localStorage`: una cookie
  `HttpOnly` no es accesible desde JavaScript, así que un XSS no puede robarla.
- Token de sesión generado con CSPRNG, almacenado del lado del servidor para poder
  **revocarlo** (a diferencia de un JWT autocontenido, que solo muere al expirar).
- Todos los endpoints existentes pasan a exigir sesión. `POST /api/progress` deja de
  aceptar cualquier llamada anónima.
- Comparación del hash en **tiempo fijo**, igual que hace `PasswordHasher.Verify` en la
  app WPF.
- **Rate limiting en el login**: sin él, PBKDF2 protege contra un atacante que robó la
  base, pero no contra uno que prueba contraseñas contra el endpoint. Aquí aplica
  directamente el token bucket de BookDork.

### D — Aislamiento (la decisión abierta)

Hay dos caminos y conviene elegir con los ojos abiertos.

#### Opción 1 — Tabla de progreso por perfil en la base compartida

Nueva tabla `Progress(ProfileId, TmdbId, Seconds, IsWatched, UpdatedAt)`.
`LocalMovie.ProgressSeconds` e `IsWatched` quedan obsoletas y se migran.

| | |
|---|---|
| ✅ | Modelo correcto: una sola fuente de verdad, simétrica para todos |
| ✅ | La app WPF también gana perfiles reales |
| ❌ | Toca **los dos** proyectos: hay que modificar MyCinema (WPF) |
| ❌ | Requiere migración de los datos existentes |
| ❌ | Contrato v2 con cambio estructural, no solo de permisos |

#### Opción 2 — Base propia del servidor para sesiones e invitados

El servidor gana su propio SQLite (`MyCinemaServer.db`) con sesiones y progreso de
invitados. El progreso del **dueño** sigue escribiéndose en `LocalMovie` como hoy,
preservando la sincronización PC↔celular que ya funciona.

| | |
|---|---|
| ✅ | **No toca MyCinema en absoluto** |
| ✅ | Conserva la sincronización con la app WPF que ya usas y valoras |
| ✅ | Riesgo bajo: lo que funciona hoy sigue igual |
| ❌ | Asimétrico: el dueño es un caso especial en el código |
| ❌ | Dos lugares donde vive "progreso" |
| ❌ | Si mañana quieres perfiles reales en la app WPF, hay que migrar igual |

**Recomendación:** Opción 2 como primer paso, con la Opción 1 documentada como destino.
Razones: entrega el objetivo sin arriesgar lo que ya funciona, y el cambio del contrato
queda acotado a permisos de lectura en vez de una reestructuración. Si el proyecto se
presenta como Proyecto de Ingeniería, la Opción 1 es más defendible académicamente
—es el modelo correcto— así que la decisión depende de si prima el resultado o el rigor.

**DECIDIDO (12-dic-2026): Opción 2.** Implementada junto con C. Además se
agregó registro abierto: cualquiera que llegue por el tailnet puede crearse una
cuenta de invitado (Tailscale ya filtra quién llega).

### E — Compatibilidad

Hoy la elección se hace **por extensión de archivo**, que es una aproximación: un `.mkv`
puede traer H.264 perfectamente compatible o HEVC que el navegador no decodifica.

Diseño:
1. **`ffprobe`** para leer los códecs reales de video y audio, en vez de adivinar por la
   extensión.
2. Tabla de decisión:

   | Video | Audio | Acción |
   |---|---|---|
   | H.264 | AAC | Directo (si es MP4) o remux (si es MKV) |
   | H.264 | DTS / TrueHD / AC3 | Remux de video + transcodificar solo audio a AAC |
   | HEVC / VC-1 / XviD | cualquiera | Transcodificar video |

3. **Transcodificación por GPU con `h264_nvenc`** en una RTX 4060.
4. Cachear el resultado de `ffprobe` por archivo: es una lectura sobre la unidad rclone
   y no debe repetirse en cada reproducción.

**IMPLEMENTADO (ago-2026).** Medidas reales sobre esta máquina, leyendo desde rclone:

| Fuente | Pipeline | Velocidad |
|---|---|---|
| 1920×800 HEVC 10 bit | GPU→CPU→GPU (mal) | **0.97x** — por debajo de tiempo real |
| 1920×800 HEVC 10 bit | 100% GPU (`-hwaccel cuda`) | **3.06x** |
| 3840×1632 HEVC 10 bit → 1080p | 100% GPU + `scale_cuda` | **1.47x** |

Conclusiones que corrigen la estimación inicial:
- El pipeline **debe** mantener los frames en memoria de GPU. Bajarlos a memoria del
  sistema para convertir 10→8 bits cuesta un factor de ~3 y deja el 1080p por debajo
  de tiempo real.
- `format=yuv420p` en `scale_cuda` es **obligatorio** con fuentes de 10 bits:
  `h264_nvenc` no acepta p010 y ffmpeg **crashea** (no da error limpio) si falta.
- Un 4K transcodifica a 1.47x: alcanza para **un** stream, no para dos simultáneos.
  Por eso se reescala a 1080p por defecto (`AnchoMaximoTranscode`).
- Hallazgo aparte: `-map 0:v:0 -map 0:a:0` es necesario. Sin mapeo explícito se
  arrastran streams extra (carátulas mjpeg, pistas múltiples) que rompen el muxer.
- El fallo de *Ichi the Killer* no era el códec de video sino
  `Cannot write moov atom before EAC3 packets parsed`: EAC3 es incompatible con
  `empty_moov` porque el header debe escribirse antes de parsear los paquetes.
  Se resuelve recodificando solo el audio, sin tocar el video.

### E.1 — HLS deja de ser opcional (hallazgo ago-2026)

Con los códecs ya resueltos, en el iPhone **seguían fallando exactamente las mismas
películas**: las 3 servidas como MP4 directo funcionaban y las 4 que pasan por ffmpeg
no, sin importar su códec. El patrón no era de códecs sino de **transporte**:

| | MP4 directo | Stream por pipe |
|---|---|---|
| Respuesta | `206 Partial Content` | `200 OK` |
| `Accept-Ranges` | `bytes` | ausente |
| `Content-Range` | presente | ausente |
| Transferencia | longitud conocida | `chunked` |

**iOS Safari exige soporte de rangos de bytes para reproducir video.** Envía un
`Range: bytes=0-1` de sondeo y, si la respuesta es 200 sin capacidad de rangos, se
niega a reproducir.

Y no se puede dar rangos sobre un stream generado al vuelo: responder "los bytes
500000 al 600000" exigiría saber de antemano dónde caen, cosa que solo se sabe
transcodificando el archivo completo.

**Consecuencia:** el MP4 fragmentado por pipe es un callejón sin salida para iOS.
La solución es **HLS**: partir el video en segmentos con una lista `.m3u8`. Cada
segmento es un archivo con tamaño conocido, iOS lo reproduce nativamente (Apple
inventó el formato), y de paso vuelve el seek libre y se habilita la calidad
adaptativa para el límite de subida.

Deja de ser "el paso natural siguiente" y pasa a ser **requisito** para cumplir el
objetivo del proyecto.

---

## 5. Orden de implementación

1. **A — Autostart.** Sin esto el objetivo no se cumple aunque todo lo demás esté.
2. **B — Tailscale.** Rápido, casi sin código, y permite probar desde fuera de inmediato
   con tu propio celular. Primer resultado visible.
3. **C — Login.** Ya con acceso remoto funcionando, cerrar la puerta.
4. **D — Progreso por perfil.** El grueso; requiere la decisión pendiente.
5. **E — Transcodificación.** Independiente del resto; se puede adelantar si molesta
   mucho que algunas películas no se vean.

---

## 6. Modelo de amenaza (reemplaza al del README)

**Qué se protege:** la biblioteca de video, el progreso de cada perfil y las
credenciales de los perfiles.

**Contra quién:**
- Internet abierto → **no alcanza el servidor**: no hay puertos abiertos, todo entra por
  el tailnet.
- Un invitado compartido → alcanza el puerto 5089 y nada más (por ACL); dentro, solo su
  propio perfil.
- Un atacante en la LAN → alcanza el puerto, pero necesita credenciales válidas.

**Qué sigue fuera de alcance:**
- Protección contra un invitado que descargue el video que está viendo. Si le das
  acceso, puede guardarlo. Es una decisión de confianza, no un control técnico.
- Auditoría de quién vio qué. No se registra.
- Cifrado del contenido en reposo.

**Qué cambia respecto al README actual:** deja de ser cierto que "no hay auth real" y
que el alcance es solo LAN. Ambas frases hay que reescribirlas cuando esto se implemente.
