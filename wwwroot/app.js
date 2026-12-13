// Cliente web de MyCinemaServer — JS vanilla, sin frameworks.
// Flujo: acceso (login/registro) → biblioteca / explorar → ficha → player.
// La sesión es una cookie HttpOnly que pone el servidor: este código nunca ve
// el token, solo pregunta /api/auth/me para saber si hay sesión.
// El progreso se reporta cada 30 s (mismo intervalo que el autoguardado del
// player WPF), al pausar y al cerrar; al terminar se marca como vista.

"use strict";

const $ = (id) => document.getElementById(id);

const pantallas = {
  acceso: $("pantalla-acceso"),
  biblioteca: $("pantalla-biblioteca"),
  explorar: $("pantalla-explorar"),
  ficha: $("pantalla-ficha"),
  player: $("pantalla-player"),
};

// Pantallas "de navegación": llevan la barra con pestañas y son a donde se
// vuelve al cerrar una ficha o el reproductor.
const CON_BARRA = ["biblioteca", "explorar", "ficha"];
let pantallaActual = null;
let pantallaBase = "biblioteca"; // última pestaña (biblioteca o explorar)

function mostrar(nombre) {
  for (const [n, el] of Object.entries(pantallas)) el.hidden = n !== nombre;
  $("barra-app").hidden = !CON_BARRA.includes(nombre);
  if (nombre === "biblioteca" || nombre === "explorar") {
    pantallaBase = nombre;
    $("tab-biblioteca").classList.toggle("activa", nombre === "biblioteca");
    $("tab-explorar").classList.toggle("activa", nombre === "explorar");
  }
  pantallaActual = nombre;
  window.scrollTo(0, 0);
}

// Construye elementos sin innerHTML. Los títulos y textos vienen de TMDB y,
// desde que hay invitados, también pasan por manos de terceros: con
// textContent nunca se interpretan como HTML (sin riesgo de XSS).
function el(tag, props = {}, ...hijos) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props)) {
    if (v === undefined || v === null) continue;
    if (k === "class") e.className = v;
    else if (k === "text") e.textContent = v;
    else if (k.startsWith("on")) e[k] = v;
    else e.setAttribute(k, v);
  }
  for (const h of hijos) if (h) e.append(h);
  return e;
}

// ── Estado del player ──
const video = $("video");
let peliActual = null;   // película en reproducción
let baseOffset = 0;      // en remux, el stream arranca en ?t= y currentTime parte de 0
let posicionSegura = 0;  // último segundo confirmado dentro del reproductor
let timerProgreso = null;
let pantallaTrasPlayer = "biblioteca";

// Segundo real dentro de la película (currentTime + offset del remux).
const segundoActual = () => baseOffset + (video.currentTime || 0);

// ── Sesión ──
// Todas las llamadas a la API pasan por aquí: si el servidor responde 401 (la
// sesión expiró o se cerró en otro lado) se vuelve al login en vez de dejar
// la pantalla a medias.
async function api(url, opciones) {
  const r = await fetch(url, opciones);
  if (r.status === 401) {
    mostrarAcceso();
    throw new Error("sin sesión");
  }
  return r;
}

let modoRegistro = false;

function ponerModo(registro) {
  modoRegistro = registro;
  $("titulo-acceso").textContent = registro ? "Crear cuenta" : "Iniciar sesión";
  $("btn-acceso").textContent = registro ? "Crear cuenta" : "Entrar";
  $("texto-cambiar").textContent = registro ? "¿Ya tienes cuenta?" : "¿No tienes cuenta?";
  $("btn-cambiar-modo").textContent = registro ? "Inicia sesión" : "Crear una";
  // Le dice al gestor de contraseñas si debe sugerir una nueva o rellenar la guardada.
  $("campo-clave").autocomplete = registro ? "new-password" : "current-password";
  $("error-acceso").hidden = true;
}

function mostrarAcceso() {
  if (peliActual) cerrarPlayer();
  ponerModo(false);
  mostrar("acceso");
}

function entrar(usuario) {
  $("perfil-activo").textContent = usuario.username;
  mostrar("biblioteca");
  cargarBiblioteca();
}

$("btn-cambiar-modo").onclick = () => ponerModo(!modoRegistro);

$("form-acceso").onsubmit = async (e) => {
  e.preventDefault();
  const boton = $("btn-acceso");
  const error = $("error-acceso");
  boton.disabled = true;
  error.hidden = true;
  try {
    const r = await fetch(modoRegistro ? "/api/auth/register" : "/api/auth/login", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ username: $("campo-usuario").value, password: $("campo-clave").value }),
    });
    if (r.ok) {
      $("campo-clave").value = "";
      entrar(await r.json());
      return;
    }
    const cuerpo = await r.json().catch(() => ({}));
    error.textContent = r.status === 429
      ? "Demasiados intentos. Espera un minuto y vuelve a probar."
      : cuerpo.error || "No se pudo entrar. Intenta de nuevo.";
    error.hidden = false;
  } catch {
    error.textContent = "No hay conexión con el servidor.";
    error.hidden = false;
  } finally {
    boton.disabled = false;
  }
};

$("btn-salir").onclick = async () => {
  await fetch("/api/auth/logout", { method: "POST" }).catch(() => {});
  mostrarAcceso();
};

async function iniciar() {
  try {
    const r = await fetch("/api/auth/me");
    if (r.ok) return entrar(await r.json());
  } catch { /* sin servidor: se muestra el login y el error saldrá al intentar */ }
  mostrarAcceso();
}

// ── Biblioteca ──
function crearCard(peli, mostrarProgreso) {
  const btn = document.createElement("button");
  btn.className = "card";

  btn.append(peli.imageUrl
    ? el("img", { src: peli.imageUrl, alt: "", loading: "lazy" })
    : el("span", { class: "sin-poster", text: peli.title }));

  if (!peli.tieneArchivo)
    btn.insertAdjacentHTML("beforeend", `<span class="no-reproducible">Sin archivo vinculado</span>`);
  else if (peli.isWatched)
    btn.insertAdjacentHTML("beforeend", `<span class="badge-vista">✓</span>`);

  if (mostrarProgreso && peli.progressSeconds > 5) {
    // Sin duración en la API, la barra es orientativa: 2 h como referencia.
    const pct = Math.min(95, (peli.progressSeconds / 7200) * 100);
    btn.insertAdjacentHTML("beforeend",
      `<span class="progreso"><div style="width:${pct}%"></div></span>`);
  }

  // "Continuar viendo" va directo al reproductor; la grilla abre la ficha,
  // donde está el botón de reproducir junto con la info de la película.
  if (peli.tieneArchivo)
    btn.onclick = mostrarProgreso ? () => reproducir(peli) : () => abrirFicha(peli.tmdbId, peli);
  return btn;
}

async function cargarBiblioteca() {
  const [todas, continuar] = await Promise.all([
    (await api("/api/movies")).json(),
    (await api("/api/continue-watching")).json(),
  ]);

  const fila = $("fila-continuar");
  fila.innerHTML = "";
  for (const p of continuar) fila.appendChild(crearCard(p, true));
  $("seccion-continuar").hidden = continuar.length === 0;

  const grilla = $("grilla");
  grilla.innerHTML = "";
  const reproducibles = todas.filter((p) => p.tieneArchivo);
  for (const p of reproducibles) grilla.appendChild(crearCard(p, false));
  $("vacio").hidden = reproducibles.length > 0;
}

// ── Explorar (catálogo TMDB) ──
const FILAS_EXPLORAR = [
  ["popular", "Populares"],
  ["now_playing", "En cines"],
  ["top_rated", "Mejor valoradas"],
  ["upcoming", "Próximamente"],
];
let explorarCargado = false;
let busquedaActual = 0; // descarta respuestas de búsquedas viejas

function crearCardCatalogo(item) {
  const btn = el("button", { class: "card", title: item.title, onclick: () => abrirFicha(item.tmdbId) },
    item.posterUrl
      ? el("img", { src: item.posterUrl, alt: "", loading: "lazy" })
      : el("span", { class: "sin-poster", text: item.title }));
  if (item.enBiblioteca) btn.append(el("span", { class: "badge-tengo", text: "EN TU BIBLIOTECA" }));
  if (item.rating) btn.append(el("span", { class: "nota", text: `★ ${item.rating}` }));
  return btn;
}

// Respuestas de error del catálogo: 503 = falta la key, 502 = TMDB no respondió.
async function avisoCatalogo(r) {
  const cuerpo = await r.json().catch(() => ({}));
  return cuerpo.detail || "No se pudo cargar el catálogo.";
}

async function cargarExplorar() {
  if (explorarCargado) return;
  const cont = $("filas-explorar");
  cont.replaceChildren();
  $("aviso-explorar").hidden = true;

  for (const [tipo, titulo] of FILAS_EXPLORAR) {
    const fila = el("div", { class: "fila" });
    cont.append(el("h2", { text: titulo }), fila);
    api(`/api/catalog/list/${tipo}`).then(async (r) => {
      if (!r.ok) {
        $("aviso-explorar").textContent = await avisoCatalogo(r);
        $("aviso-explorar").hidden = false;
        explorarCargado = false;
        return;
      }
      for (const item of await r.json()) fila.append(crearCardCatalogo(item));
    }).catch(() => {});
  }
  explorarCargado = true;
}

async function buscar(texto) {
  const id = ++busquedaActual;
  const q = texto.trim();
  $("resultados").hidden = q.length === 0;
  $("filas-explorar").hidden = q.length > 0;
  if (!q) return;

  $("titulo-resultados").textContent = "Buscando…";
  try {
    const r = await api(`/api/catalog/search?q=${encodeURIComponent(q)}`);
    if (id !== busquedaActual) return;
    const grilla = $("grilla-resultados");
    grilla.replaceChildren();
    if (!r.ok) { $("titulo-resultados").textContent = await avisoCatalogo(r); return; }
    const items = await r.json();
    $("titulo-resultados").textContent = items.length
      ? `Resultados para "${q}"` : `No se encontró nada para "${q}"`;
    for (const item of items) grilla.append(crearCardCatalogo(item));
  } catch { /* sin sesión: api() ya llevó al login */ }
}

// Espera a que deje de escribir (350 ms) para no consultar en cada tecla.
let timerBusqueda = null;
$("buscador").addEventListener("input", (e) => {
  clearTimeout(timerBusqueda);
  timerBusqueda = setTimeout(() => buscar(e.target.value), 350);
});

$("tab-biblioteca").onclick = () => { mostrar("biblioteca"); cargarBiblioteca(); };
$("tab-explorar").onclick = () => { mostrar("explorar"); cargarExplorar(); };

// ── Ficha ──
let fichaActual = 0;

function formatearDuracion(min) {
  const h = Math.floor(min / 60), m = min % 60;
  return h ? `${h} h ${m} min` : `${m} min`;
}

// `local` = la película de la biblioteca, si se abrió desde ahí. Sirve de
// respaldo: si TMDB no responde (o falta la key) se reproduce directo en vez
// de dejar al usuario sin poder ver su propia película.
async function abrirFicha(tmdbId, local = null) {
  const id = ++fichaActual;
  let r;
  try { r = await api(`/api/catalog/movie/${tmdbId}`); } catch { return; }
  if (id !== fichaActual) return;
  if (!r.ok) {
    if (local) return reproducir(local);
    alertaSuave(await avisoCatalogo(r));
    return;
  }
  const f = await r.json();

  $("ficha-fondo").style.backgroundImage = f.backdropUrl ? `url("${f.backdropUrl}")` : "none";
  $("ficha-poster").src = f.posterUrl || "";
  $("ficha-poster").hidden = !f.posterUrl;
  $("ficha-titulo").textContent = f.title;

  const meta = [f.year, f.runtime && formatearDuracion(f.runtime), f.genres.join(", ")]
    .filter(Boolean);
  if (f.rating) meta.push(`★ ${f.rating} en TMDB`);
  if (f.originalTitle && f.originalTitle !== f.title) meta.unshift(f.originalTitle);
  $("ficha-meta").textContent = meta.join(" · ");
  $("ficha-tagline").textContent = f.tagline || "";
  $("ficha-sinopsis").textContent = f.overview || "Sin sinopsis en español.";
  $("ficha-direccion").textContent = f.directors.length ? `Dirección: ${f.directors.join(", ")}` : "";

  // Reproducir solo si está en la biblioteca CON archivo.
  $("btn-reproducir").hidden = !f.tieneArchivo;
  $("btn-reproducir").onclick = async () => {
    const peli = local ?? await (await api(`/api/movies/${f.tmdbId}`)).json();
    reproducir(peli);
  };
  $("ficha-estado").textContent = f.tieneArchivo ? ""
    : f.enBiblioteca ? "Está en tu lista, pero todavía sin archivo para reproducir."
    : "No está en la biblioteca.";

  const trailer = $("btn-trailer");
  trailer.hidden = !f.trailerYoutubeKey;
  if (f.trailerYoutubeKey) trailer.href = `https://www.youtube.com/watch?v=${encodeURIComponent(f.trailerYoutubeKey)}`;

  const reparto = $("fila-reparto");
  reparto.replaceChildren(...f.cast.map((p) => el("div", { class: "actor" },
    p.photoUrl ? el("img", { src: p.photoUrl, alt: "", loading: "lazy" }) : el("span", { class: "sin-foto" }),
    el("strong", { text: p.name }),
    p.character ? el("span", { text: p.character }) : null)));
  $("seccion-reparto").hidden = f.cast.length === 0;

  $("fila-recomendadas").replaceChildren(...f.recommendations.map(crearCardCatalogo));
  $("seccion-recomendadas").hidden = f.recommendations.length === 0;

  mostrar("ficha");
}

$("btn-volver").onclick = () => {
  mostrar(pantallaBase);
  if (pantallaBase === "biblioteca") cargarBiblioteca();
};

// Aviso no bloqueante (alert() congelaría la página en la PS4/TV).
function alertaSuave(texto) {
  const a = $("aviso-explorar");
  a.textContent = texto;
  a.hidden = false;
}

// ── Player ──
function avisar(texto, ms = 4000) {
  const aviso = $("aviso-player");
  aviso.textContent = texto;
  aviso.hidden = false;
  setTimeout(() => (aviso.hidden = true), ms);
}

function reproducir(peli) {
  peliActual = peli;
  const reanudarDesde = peli.progressSeconds > 5 ? peli.progressSeconds : 0;

  $("titulo-player").textContent = peli.title;
  pantallaTrasPlayer = pantallaActual && pantallaActual !== "player" ? pantallaActual : "biblioteca";
  mostrar("player");

  ponerSubtitulos(peli.tmdbId);

  if (peli.requiereRemux) {
    // Vía HLS. El pipe de /api/stream NO sirve aquí: iOS Safari exige soporte
    // de rangos de bytes y un MP4 fragmentado generado al vuelo no puede
    // darlos (con empty_moov el archivo ni declara su duración, por eso en
    // Chrome se veía "crecer" mientras reproducía). HLS parte el video en
    // segmentos, que son archivos normales con tamaño conocido.
    //
    // El stream arranca EN el punto pedido (?t=), así que el tiempo del
    // reproductor es relativo: baseOffset lo corrige al reportar progreso.
    baseOffset = reanudarDesde;
    // El stream ya arranca en el punto pedido, así que dentro del reproductor
    // la posición correcta al cargar es 0.
    posicionSegura = 0;
    video.src = `/api/hls/${peli.tmdbId}/playlist.m3u8?t=${reanudarDesde}`;
    if (reanudarDesde > 0) avisar(`Reanudando en ${formatear(reanudarDesde)}`);
    else avisar("Preparando el stream, puede tardar unos segundos…", 5000);
  } else {
    baseOffset = 0;
    // Aquí el archivo se sirve entero, así que hay que saltar al punto guardado.
    // No se hace con un listener propio: de eso se encarga el manejador global
    // de "loadedmetadata", que además cubre las recargas (ver más abajo).
    posicionSegura = reanudarDesde;
    video.src = `/api/stream/${peli.tmdbId}`;
    if (reanudarDesde > 0) avisar(`Reanudando en ${formatear(reanudarDesde)}`);
  }

  video.play().catch(() => { /* el gesto del usuario ya cuenta como interacción */ });
  timerProgreso = setInterval(() => reportarProgreso(), 30000);
}

// Los navegadores solo entienden WebVTT en un <track>; el servidor convierte
// el .srt (o la pista incrustada) al vuelo. Si la película no tiene subtítulos
// el endpoint responde 404 y el navegador simplemente no muestra nada — no
// hace falta preguntar antes.
function ponerSubtitulos(tmdbId) {
  // Limpiar los de la película anterior: el <video> se reutiliza.
  video.querySelectorAll("track").forEach((t) => t.remove());

  const pista = document.createElement("track");
  pista.kind = "subtitles";
  pista.label = "Español";
  pista.srclang = "es";
  pista.src = `/api/subtitles/${tmdbId}`;
  pista.default = true;
  video.appendChild(pista);

  // El atributo `default` no basta: hay navegadores que lo ignoran y en iOS el
  // momento en que la pista queda disponible no es predecible. Se fuerza el
  // modo "showing" en cada punto donde puede estar ya lista, porque hacerlo de
  // más es inocuo y hacerlo de menos deja los subtítulos invisibles aunque el
  // servidor los haya entregado bien.
  const encender = () => {
    for (const t of video.textTracks) t.mode = "showing";
  };

  pista.addEventListener("load", encender);
  video.addEventListener("loadedmetadata", encender, { once: true });
  video.addEventListener("playing", encender, { once: true });
  setTimeout(encender, 1500);
}

function formatear(seg) {
  const h = Math.floor(seg / 3600), m = Math.floor((seg % 3600) / 60);
  return h > 0 ? `${h} h ${m} min` : `${m} min`;
}

async function reportarProgreso(opciones = {}) {
  if (!peliActual) return;
  const cuerpo = {
    tmdbId: peliActual.tmdbId,
    seconds: opciones.watched ? 0 : segundoActual(),
    watched: opciones.watched === true,
  };
  try {
    if (opciones.beacon && navigator.sendBeacon) {
      // Cierre de pestaña: sendBeacon sobrevive al unload.
      navigator.sendBeacon("/api/progress",
        new Blob([JSON.stringify(cuerpo)], { type: "application/json" }));
    } else {
      await api("/api/progress", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(cuerpo),
      });
    }
  } catch { /* sin red un instante: el próximo tick lo guarda */ }
}

async function cerrarPlayer(opciones = {}) {
  clearInterval(timerProgreso);
  timerProgreso = null;

  // El guardado se DISPARA pero no se espera: antes había un await aquí y con
  // el servidor ocupado transcodificando la petición tardaba, dejando la app
  // congelada en el reproductor tras pulsar la X. Salir es del usuario;
  // guardar es del sistema y puede terminar por su cuenta.
  //
  // reportarProgreso lee peliActual de forma síncrona al construir el cuerpo,
  // así que llamarlo aquí —antes de limpiar el estado— captura los datos bien.
  const guardado = (peliActual && segundoActual() > 5)
    ? reportarProgreso(opciones)
    : null;

  // Avisar al servidor de que puede soltar la sesión HLS. Sin esto ffmpeg
  // sigue transcodificando una película que ya nadie mira, ocupando disco y
  // compitiendo por la unidad rclone con la siguiente que abras.
  const id = peliActual?.tmdbId;
  if (id) {
    fetch(`/api/hls/${id}`, { method: "DELETE", keepalive: true }).catch(() => {});
  }

  video.pause();
  video.removeAttribute("src");
  video.load();
  peliActual = null;
  baseOffset = 0;

  // Volver a donde estaba (la ficha, la biblioteca o explorar).
  mostrar(pantallaTrasPlayer);      // salida inmediata

  // Refrescar "Continuar viendo" cuando el guardado haya llegado, para que la
  // lista muestre el progreso recién escrito.
  if (guardado) { try { await guardado; } catch { /* el próximo tick lo salva */ } }
  cargarBiblioteca();
}

$("btn-cerrar").onclick = () => cerrarPlayer();
// ── Recuperación de posición tras una recarga del recurso ──────────────────
//
// Cuando la red se corta a mitad de película, el navegador puede REEMPEZAR el
// recurso desde cero: vuelve a disparar "loadedmetadata" y currentTime queda en
// 0. Antes la reanudación se registraba con { once: true }, así que se aplicaba
// solo en la primera carga; en la segunda ya no existía el manejador y la
// película empezaba de nuevo, obligando a buscar el punto a mano.
//
// Ahora la posición se recuerda mientras avanza y se restaura en CADA carga.
// Un mismo manejador sirve para las dos cosas —reanudar al abrir y recuperar
// tras un corte— porque son el mismo problema: el reproductor está en 0 y
// debería estar en otro sitio.

video.addEventListener("timeupdate", () => {
  // Durante un salto currentTime es transitorio; y tras una recarga vale 0,
  // que no debe pisar la posición buena.
  if (!video.seeking && video.currentTime > 0) posicionSegura = video.currentTime;
});

video.addEventListener("loadedmetadata", () => {
  if (posicionSegura > 5 && video.currentTime < 1) {
    video.currentTime = posicionSegura;
  }
});

video.addEventListener("pause", () => { if (peliActual && !video.ended) reportarProgreso(); });
video.addEventListener("ended", () => cerrarPlayer({ watched: true }));
// El <video> SÍ sabe por qué falló: hay que preguntárselo en vez de suponer.
// Antes esto mostraba siempre "¿la unidad está montada?" ante cualquier fallo
// —de red, de códec, de fuente— y ese mensaje mandó horas de diagnóstico en la
// dirección equivocada. Un error genérico con una causa concreta miente.
const ERRORES_VIDEO = {
  1: "Reproducción cancelada",
  2: "RED: se cortó la conexión con el servidor",
  3: "DECODIFICACIÓN: el dispositivo no pudo decodificar el video",
  4: "FUENTE: el formato no es compatible o el servidor no la entregó",
};

video.addEventListener("error", () => {
  if (!peliActual) return;
  const e = video.error;
  const codigo = e ? e.code : 0;
  const detalle = ERRORES_VIDEO[codigo] || "Error desconocido";
  // El código se muestra a propósito: es lo que hay que reportar para
  // distinguir un problema de red de uno de formato.
  avisar(`[${codigo}] ${detalle}`, 10000);
  console.error("video error", codigo, e && e.message, video.currentSrc);
});

// Quedarse sin buffer NO es un error: el reproductor espera y suele
// recuperarse solo. Pero avisar en cada ocurrencia era ruido — "waiting" salta
// en cualquier pausa normal de red— y encima el texto anterior ("esperando
// datos del servidor") se confundía con los subtítulos.
//
// Solo se avisa si el vacío DURA: tres segundos sin recuperarse ya es algo que
// el usuario nota, y entonces el mensaje informa en vez de alarmar.
let avisoBuffer = null;
const marcarEspera = () => {
  if (avisoBuffer) return;
  avisoBuffer = setTimeout(() => {
    avisar("El video va lento: cargando…", 3000);
    avisoBuffer = null;
  }, 3000);
};
const cancelarEspera = () => {
  if (avisoBuffer) { clearTimeout(avisoBuffer); avisoBuffer = null; }
};

video.addEventListener("waiting", marcarEspera);
video.addEventListener("stalled", marcarEspera);
video.addEventListener("playing", cancelarEspera);
video.addEventListener("canplay", cancelarEspera);

// Si cierran la pestaña con el player abierto, no se pierde la sesión.
window.addEventListener("pagehide", () => {
  if (peliActual && segundoActual() > 5) reportarProgreso({ beacon: true });
});

iniciar();
