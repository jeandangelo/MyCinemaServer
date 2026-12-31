# =============================================================================
# iniciar.ps1 — Levanta el montaje rclone y el servidor, en ese orden.
#
# Pensado para correr desde una tarea programada (ver instalar-tarea.ps1), pero
# también sirve a mano: reemplaza las dos terminales que había que abrir.
#
# Es IDEMPOTENTE: si rclone ya está montado no lo duplica, así que se puede
# ejecutar varias veces sin romper nada.
#
# Nota de diseño: el orden no es crítico. El servidor tolera que el montaje no
# responda (Video.AccesibleAsync tiene timeout y devuelve 503 explicativo), así
# que la espera de abajo es por comodidad —que la primera petición no falle—,
# no por necesidad.
# =============================================================================

$ErrorActionPreference = 'Stop'

# ── Rutas (ajustar aquí si algo se mueve) ────────────────────────────────────
$rclone       = 'C:\rclone\rclone.exe'
$remoto       = 'mydrive:'
$unidad       = 'X:'
$servidorExe  = Join-Path $PSScriptRoot '..\publish\AlmacineServer.exe'
# Entre el `git pull` del cambio de nombre y el primer publicar.ps1 solo existe
# el exe anterior: se sigue usando ese para no dejar el servidor caído.
$exeAnterior  = Join-Path $PSScriptRoot '..\publish\MyCinemaServer.exe'
if (-not (Test-Path $servidorExe) -and (Test-Path $exeAnterior)) { $servidorExe = $exeAnterior }
$logs         = Join-Path $PSScriptRoot '..\logs'

# Mismos flags que se venían usando a mano.
# --vfs-cache-mode full        : permite escritura y seek real sobre el montaje
# --vfs-read-chunk-size 16M    : tamaño del bloque de lectura anticipada
# --vfs-read-chunk-size-limit 2G : hasta cuánto puede crecer ese bloque
# --network-mode               : monta como unidad de red (WinFsp)
#
# --vfs-cache-max-size 25G     : tope de la caché en disco. SIN esto no tiene
#                                límite: rclone guarda cada archivo que lees y
#                                crece para siempre (medido: 20,8 GB tras unos
#                                días de uso). Al llegar al tope descarta lo
#                                menos usado recientemente.
# --vfs-cache-max-age 168h     : y descarta lo que lleve más de una semana sin
#                                tocarse, aunque quepa.
$flagsRclone = @(
    'mount', $remoto, $unidad,
    '--vfs-cache-mode', 'full',
    '--vfs-cache-max-size', '25G',
    '--vfs-cache-max-age', '168h',
    '--vfs-read-chunk-size', '16M',
    '--vfs-read-chunk-size-limit', '2G',
    '--network-mode'
)

# ── Preparación ──────────────────────────────────────────────────────────────
if (-not (Test-Path $logs)) { New-Item -ItemType Directory -Path $logs | Out-Null }
$marca       = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
$logRclone   = Join-Path $logs 'rclone.log'
$logServidor = Join-Path $logs 'servidor.log'

function Registrar($texto) { Add-Content $logServidor $texto -Encoding utf8 }

# ── 1. Montaje rclone ────────────────────────────────────────────────────────
#
# El proceso vivo NO basta como señal de salud: hay que comprobar la UNIDAD.
# Caso real (13-ago-2026): al encender el PC, rclone arrancó antes de que la red
# estuviera lista y murió con
#   CRITICAL: couldn't fetch token: lookup oauth2.googleapis.com: no such host
# X: nunca apareció. Y como el servidor SÍ responde —el catálogo sale del SQLite
# en C:, no del montaje— un vigilante que solo mirara la API lo habría dado todo
# por sano mientras ninguna película se podía reproducir.
#
# Regla: la salud de cada componente se mide por lo que ese componente PROVEE,
# no por que su proceso exista.
$montada = Test-Path "$unidad\"
$rclonePid = Get-Process -Name 'rclone' -ErrorAction SilentlyContinue

if ($montada) {
    Registrar "$unidad ya estaba montada"
} else {
    Registrar "$unidad NO responde -> (re)iniciando rclone"

    # Un rclone vivo sin unidad montada es un zombi: hay que cerrarlo antes de
    # lanzar otro, o quedan dos peleando por el mismo punto de montaje.
    foreach ($z in $rclonePid) {
        Registrar "  cerrando rclone zombi (PID $($z.Id))"
        try { Stop-Process -Id $z.Id -Force -ErrorAction Stop } catch { }
    }
    if ($rclonePid) { Start-Sleep -Seconds 2 }

    if (-not (Test-Path $rclone)) { throw "No existe rclone en $rclone" }
    Start-Process -FilePath $rclone `
                  -ArgumentList ($flagsRclone + @('--log-file', $logRclone, '--log-level', 'INFO')) `
                  -WindowStyle Hidden
    Registrar "  rclone lanzado"

    # Esperar a que la unidad responda de verdad (máx. 60 s). Es generoso a
    # propósito: el fallo original fue arrancar antes de que hubiera red, y el
    # siguiente intento del vigilante llega recién en 5 minutos.
    $limite = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $limite) {
        if (Test-Path "$unidad\") { $montada = $true; break }
        Start-Sleep -Milliseconds 500
    }
    Registrar $(if ($montada) { "  $unidad montada" }
                else { "  AVISO: $unidad sigue sin responder; se reintenta en el próximo ciclo" })
}

# ── 2. ¿Hace falta tocar el servidor? ────────────────────────────────────────
#
# Si ya responde, se deja en paz: esto permite ejecutar el script cada pocos
# minutos como vigilante sin cortar una película en curso. La comprobación va
# DESPUÉS de arreglar el montaje, no antes: si no, un servidor sano enmascara
# una unidad caída y el script se va sin hacer nada — que es exactamente el
# fallo que motivó esta reescritura.
try {
    $vivo = @(Get-Process -Name 'AlmacineServer', 'MyCinemaServer' -ErrorAction SilentlyContinue)

    # No basta con que RESPONDA: tiene que ser el binario correcto.
    # Caso real: quedó corriendo el exe de bin\Debug (arrancado a mano o desde
    # el IDE), y como respondía 200, el vigilante lo daba por sano y nunca
    # levantaba el de publish\. Resultado: un servidor perfectamente vivo
    # sirviendo código de días atrás, sin ninguna señal de que algo iba mal.
    $esperado = [IO.Path]::GetFullPath($servidorExe)
    $intruso = $vivo | Where-Object {
        try { [IO.Path]::GetFullPath($_.Path) -ne $esperado } catch { $false }
    }

    if ($intruso) {
        Registrar "hay un servidor corriendo desde otra ruta:"
        foreach ($i in $intruso) { Registrar "  PID $($i.Id) -> $($i.Path)" }
        Registrar "  se reemplaza por $esperado"
    }
    elseif ($vivo) {
        # La raíz y no /api: desde que hay cuentas, /api/* responde 401 sin
        # sesión, e Invoke-WebRequest lo trata como excepción -> "no responde"
        # -> reinicio en bucle. La pantalla de login es pública y da 200.
        $r = Invoke-WebRequest 'http://localhost:5089/' -UseBasicParsing -TimeoutSec 10
        if ($r.StatusCode -eq 200) {
            Registrar "servidor sano; nada que hacer"
            exit 0
        }
    }
} catch { Registrar "el servidor no responde: se reinicia" }

# ── 3. Servidor en primer plano ──────────────────────────────────────────────
# Queda en primer plano a propósito: así la tarea programada refleja el estado
# real del servidor (si muere, la tarea termina) y detenerla lo detiene.
if (-not (Test-Path $servidorExe)) {
    throw "No existe el ejecutable en $servidorExe. Compilar con: dotnet publish -c Release -o publish"
}

# Cerrar cualquier instancia previa ANTES de arrancar.
# Detener la tarea programada no basta: el exe es nieto de la tarea
# (tarea -> powershell -> servidor) y el árbol no siempre se termina completo.
# Si queda una instancia vieja con el puerto tomado, la nueva muere al enlazar
# el socket ("address already in use") y el sistema sigue sirviendo el binario
# antiguo — un fallo silencioso: la API responde, pero no es la versión nueva.
# Política deliberada: se REEMPLAZA (no se reutiliza), para garantizar que lo
# que corre es siempre el ejecutable recién publicado.
$viejos = Get-Process -Name 'AlmacineServer', 'MyCinemaServer' -ErrorAction SilentlyContinue
foreach ($v in $viejos) {
    Add-Content $logServidor "cerrando instancia previa (PID $($v.Id))" -Encoding utf8
    try {
        Stop-Process -Id $v.Id -Force -ErrorAction Stop
        $v.WaitForExit(5000) | Out-Null
    } catch {
        Add-Content $logServidor "  no se pudo cerrar el PID $($v.Id): $($_.Exception.Message)" -Encoding utf8
    }
}

Add-Content $logServidor "iniciando servidor..." -Encoding utf8

# La salida del servidor va por Start-Process y NO por "*>>": en PowerShell 5.1
# ese operador escribe UTF-16LE, que mezclado con el UTF-8 de Add-Content deja
# el log ilegible ("A p p l i c a t i o n   s t a r t e d"). Start-Process
# vuelca los bytes crudos del proceso sin reinterpretarlos.
# Los dos archivos deben ser distintos: Start-Process rechaza el mismo destino
# para stdout y stderr.
$salida = Join-Path $logs 'servidor.out.log'
$errores = Join-Path $logs 'servidor.err.log'

$proc = Start-Process -FilePath $servidorExe `
                      -RedirectStandardOutput $salida `
                      -RedirectStandardError  $errores `
                      -WindowStyle Hidden -PassThru

# NO se espera al proceso, a propósito.
#
# Antes había un $proc.WaitForExit() aquí para que la tarea programada reflejara
# el estado del servidor. El efecto colateral lo invalidaba todo: mientras el
# servidor corría, la tarea figuraba como "Running", y con MultipleInstances =
# IgnoreNew el disparador repetido cada 5 minutos se ignoraba. Es decir, el
# vigilante solo podía actuar cuando el servidor ya estaba caído — justo el
# caso que NO cubría, porque el fallo real era un servidor sano con la unidad
# rclone muerta.
#
# Saliendo de inmediato, la tarea vuelve a "Ready" y el ciclo de 5 minutos sí
# se ejecuta. Detener el servidor es trabajo de detener.ps1, que lo mata
# explícitamente (Stop-ScheduledTask nunca bastó para eso de todos modos).
Add-Content $logServidor "servidor iniciado (PID $($proc.Id)); el vigilante seguirá comprobándolo" -Encoding utf8
