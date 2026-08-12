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

# Si ya hay un servidor SANO, no se toca y se sale.
#
# Esto es lo que permite ejecutar el script cada pocos minutos como vigilante:
# se levanta lo que falte sin cortar una película en curso. Hace falta porque
# depender de un solo disparador no alcanza — el de "al iniciar sesión" no se
# activa cuando Windows tiene el Inicio rápido puesto, porque apagar el PC
# hiberna la sesión en vez de cerrarla y al encender no hay inicio de sesión.
#
# Sano = el proceso existe Y la API responde. Un proceso vivo que no responde
# es peor que ninguno: ocupa el puerto y no sirve nada.
try {
    if (Get-Process -Name 'MyCinemaServer' -ErrorAction SilentlyContinue) {
        $r = Invoke-WebRequest 'http://localhost:5089/api/movies' -UseBasicParsing -TimeoutSec 10
        if ($r.StatusCode -eq 200) { exit 0 }
    }
} catch { /* no responde: sigue el arranque normal, que cierra lo que haya */ }

# ── Rutas (ajustar aquí si algo se mueve) ────────────────────────────────────
$rclone       = 'C:\rclone\rclone.exe'
$remoto       = 'mydrive:'
$unidad       = 'X:'
$servidorExe  = Join-Path $PSScriptRoot '..\publish\MyCinemaServer.exe'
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

Add-Content $logServidor "`n===== $marca | arranque =====" -Encoding utf8

# ── 1. Montaje rclone ────────────────────────────────────────────────────────
$yaCorre = Get-Process -Name 'rclone' -ErrorAction SilentlyContinue
if ($yaCorre) {
    Add-Content $logServidor "rclone ya estaba corriendo (PID $($yaCorre.Id -join ', '))" -Encoding utf8
} else {
    if (-not (Test-Path $rclone)) { throw "No existe rclone en $rclone" }
    Start-Process -FilePath $rclone `
                  -ArgumentList ($flagsRclone + @('--log-file', $logRclone, '--log-level', 'INFO')) `
                  -WindowStyle Hidden
    Add-Content $logServidor "rclone lanzado" -Encoding utf8
}

# ── 2. Esperar a que el montaje responda (máx. 40 s) ─────────────────────────
$limite = (Get-Date).AddSeconds(40)
$listo  = $false
while ((Get-Date) -lt $limite) {
    if (Test-Path "$unidad\") { $listo = $true; break }
    Start-Sleep -Milliseconds 500
}
Add-Content $logServidor $(if ($listo) { "$unidad montada" }
                          else { "AVISO: $unidad no respondió en 40s; el servidor arranca igual y devolverá 503 hasta que aparezca" }) -Encoding utf8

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
$viejos = Get-Process -Name 'MyCinemaServer' -ErrorAction SilentlyContinue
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
                      -NoNewWindow -PassThru

# Esperar aquí mantiene la tarea programada reflejando el estado real del
# servidor: si el proceso muere, la tarea termina.
$proc.WaitForExit()
Add-Content $logServidor "el servidor terminó con código $($proc.ExitCode)" -Encoding utf8
