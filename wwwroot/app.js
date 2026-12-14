// Cliente web de MyCinemaServer — JS vanilla, sin frameworks.
// Flujo: acceso (login/registro) → biblioteca / explorar → ficha → player.
// La sesión es una cookie HttpOnly que pone el servidor: este código nunca ve
// el token, solo pregunta /api/auth/me para saber si hay sesión.
// El progreso se reporta cada 30 s (mismo intervalo que el autoguardado del
// player WPF), al pausar y al cerrar; al terminar se marca como vista.

"use strict";

// Compatibilidad con navegadores viejos (el de la PS4 es un WebKit de 2018):
// por eso este archivo evita "?.", "??" y "catch {" sin variable, y aquí se
// rellena replaceChildren, que llegó a WebKit recién en 2020.
if (!Element.prototype.replaceChildren) {
  Element.prototype.replaceChildren = function (...nodos) {
    while (this.firstChild) this.removeChild(this.firstChild);
    this.append(...nodos);
  };
}

const $ = (id) => document.getElementById(id);

const pantallas = {
  acceso: $("pantalla-acceso"),
  biblioteca: $("pantalla-biblioteca"),
  explorar: $("pantalla-explorar"),
  agregar: $("pantalla-agregar"),
  ficha: $("pantalla-ficha"),
  player: $("pantalla-player"),
};

// Pantallas "de navegación": llevan la barra con pestañas y son a donde se
// vuelve al cerrar una ficha o el reproductor.
const CON_BARRA = ["biblioteca", "explorar", "agregar", "ficha"];
const PESTANAS = ["biblioteca", "explorar", "agregar"];
let usuarioActual = null;
let pantallaActual = null;
let pantallaBase = "biblioteca"; // última pestaña (biblioteca o explorar)

function mostrar(nombre) {
  for (const [n, el] of Object.entries(pantallas)) el.hidden = n !== nombre;
  $("barra-app").hidden = !CON_BARRA.includes(nombre);
  if (PESTANAS.includes(nombre)) {
    pantallaBase = nombre;
    for (const p of PESTANAS) $(`tab-${p}`).classList.toggle("activa", p === nombre);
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

// Foto de perfil o, si no hay, la inicial del nombre en un círculo. La URL
// lleva ?v= para que al cambiar la foto no se vea la anterior desde caché.
let versionFotos = Date.now();
function avatar(userId, username, tamano = 32) {
  const inicial = el("span", { class: "avatar-circulo", text: (username || "?").charAt(0).toUpperCase() });
  inicial.style.cssText = `width:${tamano}px;height:${tamano}px;font-size:${Math.round(tamano * 0.45)}px`;
  if (!userId) return inicial;
  const img = el("img", { class: "avatar-circulo", alt: "", src: `/api/users/${userId}/avatar?v=${versionFotos}` });
  img.style.cssText = `width:${tamano}px;height:${tamano}px`;
  img.onerror = () => img.replaceWith(inicial); // 404 = sin foto
  return img;
}

function pintarMiFoto() {
  $("btn-mi-foto").replaceChildren(avatar(usuarioActual.id, usuarioActual.username, 30));
}

$("btn-mi-foto").onclick = () => {
  $("foto-actual").replaceChildren(avatar(usuarioActual.id, usuarioActual.username, 96));
  $("estado-foto").textContent = "";
  $("panel-foto").hidden = false;
};
$("btn-cerrar-foto").onclick = () => { $("panel-foto").hidden = true; };
$("btn-cambiar-foto").onclick = () => $("input-foto").click();

$("input-foto").onchange = async (e) => {
  const archivo = e.target.files[0];
  e.target.value = "";
  if (!archivo) return;
  $("estado-foto").textContent = "Subiendo…";
  let r;
  try {
    r = await api("/api/me/avatar", { method: "POST", headers: { "Content-Type": archivo.type }, body: archivo });
  } catch (_) { return; }
  if (!r.ok) {
    const c = await r.json().catch(() => ({}));
    $("estado-foto").textContent = c.error || "No se pudo subir la foto.";
    return;
  }
  versionFotos = Date.now();
  $("foto-actual").replaceChildren(avatar(usuarioActual.id, usuarioActual.username, 96));
  pintarMiFoto();
  $("estado-foto").textContent = "Foto actualizada.";
};

$("btn-quitar-foto").onclick = async () => {
  try { await api("/api/me/avatar", { method: "DELETE" }); } catch (_) { return; }
  versionFotos = Date.now();
  $("foto-actual").replaceChildren(avatar(usuarioActual.id, usuarioActual.username, 96));
  pintarMiFoto();
  $("estado-foto").textContent = "Foto quitada.";
};

function entrar(usuario) {
  usuarioActual = usuario;
  pintarMiFoto();
  $("seccion-mis-pedidos").hidden = true;
  $("perfil-activo").textContent = usuario.username;
  // La pestaña es solo comodidad: el servidor rechaza /api/admin/* (403) a
  // quien no sea admin, aunque alguien la muestre a mano.
  $("tab-agregar").hidden = !usuario.esAdmin;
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
  } catch (_) {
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
  } catch (_) { /* sin servidor: se muestra el login y el error saldrá al intentar */ }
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

// ── Reseñas y pedidos ──
const NOMBRES_ESTADO = { pendiente: "Pendiente", agregada: "¡Ya está disponible!", rechazada: "No se va a agregar" };

function estrellas(n) {
  if (!n) return "";
  return "★".repeat(Math.floor(n)) + (n % 1 ? "½" : "");
}

// Opciones del selector de nota: "Sin nota", ½, ★, ★½ … ★★★★★
(() => {
  const sel = $("resena-nota");
  sel.append(el("option", { value: "", text: "Sin nota" }));
  for (let n = 0.5; n <= 5; n += 0.5) sel.append(el("option", { value: String(n), text: n === 0.5 ? "½" : estrellas(n) }));
})();

let resenaTmdbId = 0;

async function cargarResenas(tmdbId) {
  resenaTmdbId = tmdbId;
  $("resena-nota").value = "";
  $("resena-texto").value = "";
  $("btn-borrar-resena").hidden = true;
  $("estado-resena").textContent = "";
  let lista = [];
  try { lista = await (await api(`/api/reviews/${tmdbId}`)).json(); } catch (_) { return; }
  if (tmdbId !== resenaTmdbId) return;

  const mia = lista.find((r) => r.mine);
  if (mia) {
    $("resena-nota").value = mia.rating ? String(mia.rating) : "";
    $("resena-texto").value = mia.text || "";
    $("btn-borrar-resena").hidden = false;
  }
  $("lista-resenas").replaceChildren(...lista.map((r) => el("div", { class: "resena" },
    el("div", { class: "resena-cabecera" },
      avatar(r.userId, r.username, 28),
      el("span", { class: "autor", text: r.username },
        r.isOwner ? el("span", { class: "etiqueta", text: "dueño" }) : null,
        r.mine ? el("span", { class: "etiqueta", text: "(tú)" }) : null),
      r.rating ? el("span", { class: "estrellas", text: estrellas(r.rating) }) : null),
    r.text ? el("p", { text: r.text }) : null)));
  $("seccion-resenas").hidden = lista.length === 0;
}

$("btn-guardar-resena").onclick = async () => {
  const nota = $("resena-nota").value;
  const cuerpo = { rating: nota ? Number(nota) : null, text: $("resena-texto").value };
  $("estado-resena").textContent = "Guardando…";
  let r;
  try {
    r = await api(`/api/reviews/${resenaTmdbId}`, {
      method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify(cuerpo),
    });
  } catch (_) { return; }
  if (!r.ok) {
    const e = await r.json().catch(() => ({}));
    $("estado-resena").textContent = e.error || e.detail || "No se pudo guardar.";
    return;
  }
  await cargarResenas(resenaTmdbId);
  $("estado-resena").textContent = "Guardada.";
};

$("btn-borrar-resena").onclick = async () => {
  try { await api(`/api/reviews/${resenaTmdbId}`, { method: "DELETE" }); } catch (_) { return; }
  await cargarResenas(resenaTmdbId);
  $("estado-resena").textContent = "Reseña borrada.";
};

// Botón "Pedir" de la ficha: solo invitados y solo si no se puede reproducir.
async function cargarPedido(f) {
  const btn = $("btn-pedir"), estado = $("estado-pedido");
  btn.hidden = true;
  estado.hidden = true;
  if ((usuarioActual && usuarioActual.esAdmin) || f.tieneArchivo) return;

  let r;
  try { r = await api(`/api/requests/${f.tmdbId}`); } catch (_) { return; }
  const pedido = r.status === 200 ? await r.json() : null;

  if ((pedido && pedido.status) === "pendiente") {
    estado.textContent = `Ya la pediste el ${pedido.createdAt}. `;
    estado.append(el("button", { class: "enlace", text: "Cancelar pedido", onclick: async () => {
      await api(`/api/requests/${f.tmdbId}`, { method: "DELETE" }).catch(() => {});
      cargarPedido(f);
    } }));
    estado.hidden = false;
    return;
  }
  if ((pedido && pedido.status) === "rechazada") {
    estado.textContent = "La pediste, pero no se va a agregar por ahora.";
    estado.hidden = false;
  }
  btn.hidden = false;
  btn.textContent = pedido ? "Pedirla de nuevo" : "Pedir esta película";
  btn.onclick = async () => {
    btn.disabled = true;
    try {
      const resp = await api("/api/requests", {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ tmdbId: f.tmdbId }),
      });
      const cuerpo = await resp.json().catch(() => ({}));
      if (!resp.ok) toast(cuerpo.error || cuerpo.detail || "No se pudo pedir.", true);
      else toast(`Pediste "${f.title}". Te aparecerá en tu biblioteca cuando esté.`);
    } catch (_) { /* api() ya llevó al login */ }
    btn.disabled = false;
    cargarPedido(f);
  };
}

function filaPedido(p, acciones) {
  return el("li", { class: "pedido" },
    p.posterUrl ? el("img", { src: p.posterUrl, alt: "", loading: "lazy" }) : el("span", { class: "sin-img" }),
    el("div", { class: "info" },
      el("div", { text: [p.title, p.year].filter(Boolean).join(" · ") }),
      el("div", { class: "detalle" },
        el("span", { class: `estado-${p.status}`, text: NOMBRES_ESTADO[p.status] || p.status }),
        ` · ${p.username} · ${p.createdAt}`,
        p.note ? ` · "${p.note}"` : "")),
    acciones);
}

// Biblioteca del invitado: sus pedidos y en qué van.
async function cargarMisPedidos() {
  if (!usuarioActual || usuarioActual.esAdmin) return;
  let lista = [];
  try { lista = await (await api("/api/requests")).json(); } catch (_) { return; }
  $("lista-mis-pedidos").replaceChildren(...lista.map((p) => {
    const li = filaPedido(p, null);
    li.onclick = () => abrirFicha(p.tmdbId);
    li.style.cursor = "pointer";
    return li;
  }));
  $("seccion-mis-pedidos").hidden = lista.length === 0;
}

// Pestaña Agregar del admin: pedidos de todos.
async function cargarPedidosAdmin() {
  let lista = [];
  try { lista = await (await api("/api/admin/requests")).json(); } catch (_) { return; }
  $("lista-pedidos").replaceChildren(...lista.map((p) => filaPedido(p,
    p.status === "pendiente"
      ? el("div", {},
          el("button", { class: "btn-chico", text: "Ver", onclick: () => abrirFicha(p.tmdbId) }), " ",
          el("button", { class: "btn-chico", text: "Rechazar", onclick: async () => {
            await api(`/api/admin/requests/${p.id}/reject`, { method: "POST" }).catch(() => {});
            cargarPedidosAdmin();
          } }))
      : null)));
  $("seccion-pedidos").hidden = lista.length === 0;
}

async function cargarBiblioteca() {
  cargarMisPedidos();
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
  } catch (_) { /* sin sesión: api() ya llevó al login */ }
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
  try { r = await api(`/api/catalog/movie/${tmdbId}`); } catch (_) { return; }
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
    const peli = local || await (await api(`/api/movies/${f.tmdbId}`)).json();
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

  cargarResenas(f.tmdbId);
  cargarPedido(f);

  $("fila-recomendadas").replaceChildren(...f.recommendations.map(crearCardCatalogo));
  $("seccion-recomendadas").hidden = f.recommendations.length === 0;

  mostrar("ficha");
}

// ── Agregar (solo admin) ──
// Paso 1: lista de videos de la carpeta. Paso 2: buscar en TMDB qué película
// es (la búsqueda parte con lo que se deduce del nombre del archivo).
let archivos = [];
let carpetasSaltadas = [];
let archivoElegido = null;

function toast(texto, error = false) {
  const t = el("div", { class: error ? "toast error" : "toast", text: texto });
  document.body.append(t);
  setTimeout(() => t.remove(), 4000);
}

function formatearTamano(bytes) {
  if (!bytes) return "";
  const gb = bytes / 1024 ** 3;
  return gb >= 1 ? `${gb.toFixed(1)} GB` : `${Math.round(bytes / 1024 ** 2)} MB`;
}

async function cargarArchivos() {
  const aviso = $("aviso-agregar");
  aviso.textContent = "Leyendo la carpeta de películas…";
  aviso.hidden = false;
  $("lista-archivos").replaceChildren();
  let r;
  try { r = await api("/api/admin/files"); } catch (_) { return; }
  if (!r.ok) {
    const cuerpo = await r.json().catch(() => ({}));
    aviso.textContent = cuerpo.detail || cuerpo.title || "No se pudo leer la carpeta.";
    return;
  }
  const datos = await r.json();
  archivos = datos.files;
  carpetasSaltadas = datos.skippedFolders || [];
  pintarArchivos();
}

function pintarArchivos() {
  const verTodos = $("ver-vinculados").checked;
  const visibles = archivos.filter((a) => verTodos || !a.linkedTmdbId);
  const aviso = $("aviso-agregar");
  const pendientes = archivos.filter((a) => !a.linkedTmdbId).length;
  aviso.hidden = visibles.length > 0 && carpetasSaltadas.length === 0;
  const textos = [];
  if (visibles.length === 0)
    textos.push(archivos.length === 0
      ? "La carpeta de películas está vacía."
      : "Todos los archivos ya están vinculados. Sube uno nuevo a la carpeta y aparecerá aquí.");
  if (carpetasSaltadas.length)
    textos.push(`No se pudieron leer estas carpetas (reintenta en un rato): ${carpetasSaltadas.join(", ")}`);
  aviso.textContent = textos.join(" ");

  $("lista-archivos").replaceChildren(...visibles.map((a) => {
    const detalle = el("p", { class: "detalle" });
    if (a.linkedTmdbId) detalle.append(el("span", { class: "vinculado", text: `✓ ${a.linkedTitle || "Vinculado"}` }), " · ");
    detalle.append(`${a.path}${a.bytes ? " · " + formatearTamano(a.bytes) : ""}`);

    const acciones = el("div", {});
    if (a.linkedTmdbId) {
      acciones.append(el("button", { class: "btn-chico", text: "Desvincular", onclick: () => desvincular(a) }));
    } else {
      acciones.append(el("button", { class: "btn-chico principal", text: "Vincular", onclick: () => abrirVincular(a) }));
    }
    return el("li", { class: "archivo" },
      el("div", { class: "info" }, el("p", { class: "nombre", text: a.name }), detalle),
      acciones);
  }));
  $("tab-agregar").textContent = pendientes ? `Agregar (${pendientes})` : "Agregar";
}

$("ver-vinculados").onchange = pintarArchivos;

function abrirVincular(archivo) {
  archivoElegido = archivo;
  $("archivo-elegido").textContent = `Archivo: ${archivo.path}`;
  $("buscador-vincular").value = archivo.suggestion;
  $("panel-vincular").hidden = false;
  buscarParaVincular(archivo.suggestion, archivo.suggestionYear);
}

$("btn-cerrar-panel").onclick = () => { $("panel-vincular").hidden = true; archivoElegido = null; };

let busquedaVincular = 0;
async function buscarParaVincular(texto, anio = null) {
  const id = ++busquedaVincular;
  const q = texto.trim();
  const grilla = $("resultados-vincular");
  grilla.replaceChildren();
  if (!q) { $("estado-vincular").textContent = ""; return; }
  $("estado-vincular").textContent = "Buscando en TMDB…";
  let url = `/api/catalog/search?q=${encodeURIComponent(q)}`;
  if (anio) url += `&year=${anio}`;
  let r;
  try { r = await api(url); } catch (_) { return; }
  if (id !== busquedaVincular) return;
  if (!r.ok) { $("estado-vincular").textContent = await avisoCatalogo(r); return; }
  let items = await r.json();
  // Con el año del nombre a veces no hay resultados (TMDB usa la fecha de
  // estreno del país de origen): se reintenta sin año antes de rendirse.
  if (items.length === 0 && anio) return buscarParaVincular(texto, null);
  $("estado-vincular").textContent = items.length
    ? "Toca la película correcta para vincularla." : "Sin resultados. Prueba con otro título (el original suele funcionar).";
  grilla.replaceChildren(...items.map((item) => {
    const card = crearCardCatalogo(item);
    card.onclick = () => vincular(item);
    card.append(el("span", { class: "detalle-card", text: [item.title, item.year].filter(Boolean).join(" · ") }));
    return card;
  }));
}

let timerVincular = null;
$("buscador-vincular").addEventListener("input", (e) => {
  clearTimeout(timerVincular);
  timerVincular = setTimeout(() => buscarParaVincular(e.target.value), 350);
});

async function vincular(item) {
  if (!archivoElegido) return;
  $("estado-vincular").textContent = `Vinculando con "${item.title}"…`;
  let r;
  try {
    r = await api("/api/admin/link", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ path: archivoElegido.path, tmdbId: item.tmdbId }),
    });
  } catch (_) { return; }
  const cuerpo = await r.json().catch(() => ({}));
  if (!r.ok) { $("estado-vincular").textContent = cuerpo.error || cuerpo.detail || "No se pudo vincular."; return; }

  archivoElegido.linkedTmdbId = cuerpo.tmdbId;
  archivoElegido.linkedTitle = cuerpo.title;
  $("panel-vincular").hidden = true;
  archivoElegido = null;
  pintarArchivos();
  cargarPedidosAdmin(); // el vínculo cumple los pedidos de esa película
  toast(`"${cuerpo.title}" ya está en tu biblioteca.`);
}

async function desvincular(archivo) {
  // Sin confirm(): congela la página en la PS4/TV. Desvincular no borra nada
  // y se deshace vinculando de nuevo, así que basta con avisar después.
  let r;
  try { r = await api(`/api/admin/unlink/${archivo.linkedTmdbId}`, { method: "POST" }); } catch (_) { return; }
  if (!r.ok) return toast("No se pudo desvincular.", true);
  toast(`"${archivo.linkedTitle}" quedó sin archivo. El archivo no se borró.`);
  archivo.linkedTmdbId = null;
  archivo.linkedTitle = null;
  pintarArchivos();
}

$("tab-agregar").onclick = () => { mostrar("agregar"); cargarPedidosAdmin(); cargarArchivos(); };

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

// ── Una persona por película ──
// Antes de abrir el reproductor se "toma" la película. Si la tiene otra
// persona, se muestra quién y no se abre nada. Mientras se ve, un latido cada
// 15 s la mantiene tomada; si el latido se corta, el servidor la libera solo.
let timerLatido = null;

function mostrarEnUso(info) {
  $("en-uso-avatar").replaceChildren(avatar(info.userId, info.username, 88));
  $("en-uso-texto").replaceChildren(el("strong", { text: info.username }), " está viendo esta película ahora.");
  $("aviso-en-uso").hidden = false;
}
$("btn-en-uso-ok").onclick = () => { $("aviso-en-uso").hidden = true; };

let tokenVideo = "";
const conToken = (url) => tokenVideo ? `${url}${url.indexOf("?") >= 0 ? "&" : "?"}k=${encodeURIComponent(tokenVideo)}` : url;

async function reproducir(peli) {
  let r;
  try { r = await api(`/api/playback/${peli.tmdbId}/start`, { method: "POST" }); } catch (_) { return; }
  if (r.status === 409) return mostrarEnUso(await r.json());
  // Token del video: algunos navegadores (PS4) piden el <video> sin cookie.
  try { tokenVideo = (await r.json()).k || ""; } catch (_) { tokenVideo = ""; }

  clearInterval(timerLatido);
  timerLatido = setInterval(() => {
    if (peliActual) fetch(`/api/playback/${peliActual.tmdbId}/start`, { method: "POST" }).catch(() => {});
  }, 15000);
  abrirReproductor(peli);
}

function abrirReproductor(peli) {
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
    video.src = conToken(`/api/hls/${peli.tmdbId}/playlist.m3u8?t=${reanudarDesde}`);
    if (reanudarDesde > 0) avisar(`Reanudando en ${formatear(reanudarDesde)}`);
    else avisar("Preparando el stream, puede tardar unos segundos…", 5000);
  } else {
    baseOffset = 0;
    // Aquí el archivo se sirve entero, así que hay que saltar al punto guardado.
    // No se hace con un listener propio: de eso se encarga el manejador global
    // de "loadedmetadata", que además cubre las recargas (ver más abajo).
    posicionSegura = reanudarDesde;
    video.src = conToken(`/api/stream/${peli.tmdbId}`);
    if (reanudarDesde > 0) avisar(`Reanudando en ${formatear(reanudarDesde)}`);
  }

  diagnosticoReproduciendo = false;
  diagnosticar(`abrir ${peli.tmdbId} ${peli.requiereRemux ? "HLS" : "directo"}`);
  video.play().catch((err) => diagnosticar(`play() rechazado: ${err && err.name}`));
  timerProgreso = setInterval(() => reportarProgreso(), 30000);

  // Cortar escenas es cosa del dueño: el banco de escenas es suyo.
  inicioEscena = null;
  actualizarBotonEscena();
  $("btn-escena").hidden = !(usuarioActual && usuarioActual.esAdmin);
}

// ── Cortar escenas ──
// Lo mismo que [I] y [O] en el reproductor de la app WPF: dos marcas y la
// escena queda guardada en el banco de escenas, sin etiquetas. Se etiqueta
// después, en el Etiquetador de la app de escritorio. Aquí no hay ventana
// de etiquetado a propósito: cortar no debe sacarte de la película.
let inicioEscena = null;   // segundo real del inicio marcado (null = sin marcar)

// "1:02:03" / "4:05": para los avisos.
function reloj(seg) {
  const s = Math.floor(seg), h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60);
  const ss = String(s % 60).padStart(2, "0");
  return h > 0 ? `${h}:${String(m).padStart(2, "0")}:${ss}` : `${m}:${ss}`;
}

function actualizarBotonEscena() {
  const b = $("btn-escena");
  b.classList.toggle("marcando", inicioEscena !== null);
  b.textContent = inicioEscena === null ? "✂ Inicio" : `✂ Cortar (desde ${reloj(inicioEscena)})`;
}

function marcarInicioEscena() {
  inicioEscena = segundoActual();
  actualizarBotonEscena();
  avisar(`Inicio marcado en ${reloj(inicioEscena)}. Vuelve a tocar ✂ al final de la escena.`);
}

async function cortarEscena() {
  if (!peliActual) return;
  if (inicioEscena === null) { avisar("Primero marca el inicio de la escena."); return; }
  const fin = segundoActual();
  if (fin <= inicioEscena) {
    // Pasa si retrocediste después de marcar: se empieza de nuevo.
    inicioEscena = null;
    actualizarBotonEscena();
    avisar("El final quedó antes del inicio. Vuelve a marcar el inicio.");
    return;
  }
  const cuerpo = { tmdbId: peliActual.tmdbId, in: inicioEscena, out: fin };
  // Igual que en la app: el inicio se consume aunque el guardado falle.
  inicioEscena = null;
  actualizarBotonEscena();
  try {
    const r = await api("/api/admin/scenes", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(cuerpo),
    });
    const datos = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(datos.error || datos.detail || datos.title || `error ${r.status}`);
    avisar(`✅ Escena ${datos.id} guardada (${reloj(cuerpo.in)} → ${reloj(cuerpo.out)})`);
  } catch (e) {
    avisar(`⚠ No se pudo guardar la escena: ${e.message}`, 8000);
  }
}

$("btn-escena").onclick = () => (inicioEscena === null ? marcarInicioEscena() : cortarEscena());

// Teclado (PC o TV con teclado): I marca el inicio, O corta. Mismas teclas
// que la app WPF.
document.addEventListener("keydown", (e) => {
  if (pantallaActual !== "player" || !(usuarioActual && usuarioActual.esAdmin)) return;
  if (e.ctrlKey || e.metaKey || e.altKey) return;
  const k = e.key.toLowerCase();
  if (k === "i") { marcarInicioEscena(); e.preventDefault(); }
  else if (k === "o") { cortarEscena(); e.preventDefault(); }
});

// Los navegadores solo entienden WebVTT en un <track>; el servidor convierte
// el .srt (o la pista incrustada) al vuelo. Si la película no tiene subtítulos
// el endpoint responde 404 y el navegador simplemente no muestra nada — no
// hace falta preguntar antes.
function ponerSubtitulos(tmdbId) {
  // Limpiar los de la película anterior: el <video> se reutiliza.
  video.querySelectorAll("track").forEach((t) => t.remove());
  cuesPropios = [];
  textoSubtitulo.textContent = "";

  // La PS4 reproduce el video pero NO dibuja las pistas <track> (14-dic-2026).
  // Ahí los subtítulos los pinta la página: se baja el mismo WebVTT y se
  // muestra el texto que corresponde al segundo actual.
  if (SUBTITULOS_PROPIOS) {
    fetch(conToken(`/api/subtitles/${tmdbId}`), { credentials: "same-origin" })
      .then((r) => (r.ok ? r.text() : ""))
      .then((vtt) => {
        cuesPropios = leerVtt(vtt);
        diagnosticar(`subtítulos propios: ${cuesPropios.length} líneas`);
      })
      .catch(() => {});
    return;
  }

  const pista = document.createElement("track");
  pista.kind = "subtitles";
  pista.label = "Español";
  pista.srclang = "es";
  pista.src = conToken(`/api/subtitles/${tmdbId}`);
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

// ── Subtítulos dibujados por la página (navegadores sin <track>, PS4) ──
const SUBTITULOS_PROPIOS = /PlayStation/i.test(navigator.userAgent);
const textoSubtitulo = $("subtitulo-propio");
let cuesPropios = [];

function aSegundos(marca) {
  // "01:02:03.456" o "02:03.456"
  const p = marca.trim().replace(",", ".").split(":").map(Number);
  return p.length === 3 ? p[0] * 3600 + p[1] * 60 + p[2] : p[0] * 60 + p[1];
}

function leerVtt(vtt) {
  const cues = [];
  for (const bloque of vtt.replace(/\r/g, "").split(/\n\n+/)) {
    const lineas = bloque.split("\n");
    const i = lineas.findIndex((l) => l.indexOf("-->") >= 0);
    if (i < 0) continue;
    const [ini, fin] = lineas[i].split("-->");
    const texto = lineas.slice(i + 1).join("\n").replace(/<[^>]+>/g, "").trim();
    if (texto) cues.push({ ini: aSegundos(ini), fin: aSegundos(fin.trim().split(" ")[0]), texto });
  }
  return cues;
}

video.addEventListener("timeupdate", () => {
  if (!cuesPropios.length) return;
  const ahora = segundoActual();
  const cue = cuesPropios.find((c) => ahora >= c.ini && ahora <= c.fin);
  const texto = cue ? cue.texto : "";
  // textContent (nunca innerHTML): el texto viene de un archivo externo.
  if (textoSubtitulo.textContent !== texto) textoSubtitulo.textContent = texto;
});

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
  } catch (_) { /* sin red un instante: el próximo tick lo guarda */ }
}

async function cerrarPlayer(opciones = {}) {
  clearInterval(timerProgreso);
  timerProgreso = null;
  clearInterval(timerLatido);
  timerLatido = null;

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
  const id = (peliActual && peliActual.tmdbId);
  if (id) {
    fetch(`/api/hls/${id}`, { method: "DELETE", keepalive: true }).catch(() => {});
    // Liberar la película: quien estaba esperando ya puede verla.
    fetch(`/api/playback/${id}/stop`, { method: "POST", keepalive: true }).catch(() => {});
  }

  video.pause();
  video.removeAttribute("src");
  video.load();
  peliActual = null;
  baseOffset = 0;
  cuesPropios = [];
  textoSubtitulo.textContent = "";
  if (enPantallaCompleta()) { try { (document.exitFullscreen || document.webkitExitFullscreen).call(document); } catch (_) {} }

  // Volver a donde estaba (la ficha, la biblioteca o explorar).
  mostrar(pantallaTrasPlayer);      // salida inmediata

  // Refrescar "Continuar viendo" cuando el guardado haya llegado, para que la
  // lista muestre el progreso recién escrito.
  if (guardado) { try { await guardado; } catch (_) { /* el próximo tick lo salva */ } }
  cargarBiblioteca();
}

$("btn-cerrar").onclick = () => cerrarPlayer();

// Pantalla completa del contenedor, no del <video>: así los subtítulos que
// pinta la página siguen encima (PS4). Con prefijo webkit para WebKit viejo.
const botonPantallaCompleta = $("btn-pantalla-completa");
const pantallaPlayer = $("pantalla-player");
const enPantallaCompleta = () => document.fullscreenElement || document.webkitFullscreenElement;
const puedePantallaCompleta = !!(pantallaPlayer.requestFullscreen || pantallaPlayer.webkitRequestFullscreen);
botonPantallaCompleta.hidden = !(SUBTITULOS_PROPIOS && puedePantallaCompleta);
botonPantallaCompleta.onclick = () => {
  try {
    if (enPantallaCompleta()) {
      (document.exitFullscreen || document.webkitExitFullscreen).call(document);
    } else {
      const pedir = pantallaPlayer.requestFullscreen || pantallaPlayer.webkitRequestFullscreen;
      const r = pedir.call(pantallaPlayer);
      if (r && r.catch) r.catch((e) => diagnosticar(`pantalla completa rechazada: ${e && e.name}`));
    }
  } catch (e) { diagnosticar(`pantalla completa falló: ${e && e.name}`); }
};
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
  diagnosticar(`error ${codigo} ${(e && e.message) || ""} en ${video.currentSrc}`);
});

// Cuenta al servidor qué formatos acepta este aparato y qué pasó. En la PS4
// o una tele no hay consola de desarrollador: esto queda en el log del PC.
function diagnosticar(evento) {
  const puede = (t) => { try { return video.canPlayType(t) || "no"; } catch (_) { return "?"; } };
  const texto = `${evento} | mp4 h264: ${puede('video/mp4; codecs="avc1.640028, mp4a.40.2"')}` +
    ` | hls: ${puede("application/vnd.apple.mpegurl")} | MSE: ${typeof window.MediaSource !== "undefined"}`;
  fetch("/api/diag", { method: "POST", body: texto, credentials: "same-origin" }).catch(() => {});
}
let diagnosticoReproduciendo = false;
video.addEventListener("playing", () => { if (!diagnosticoReproduciendo) { diagnosticoReproduciendo = true; diagnosticar("reproduciendo"); } });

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
  // Soltar la película para que otro pueda verla sin esperar los 45 s.
  if (peliActual && navigator.sendBeacon) navigator.sendBeacon(`/api/playback/${peliActual.tmdbId}/stop`);
  if (peliActual && segundoActual() > 5) reportarProgreso({ beacon: true });
});

iniciar();
