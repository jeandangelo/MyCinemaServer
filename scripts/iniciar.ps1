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
$servidorExe  = Join-Path $PSScriptRoot '..\publish\MyCinemaServer.exe'
$logs         = Join-Path $PSScriptRoot '..\logs'

# Mismos flags que se venían usando a mano.
# --vfs-cache-mode full        : permite escritura y seek real sobre el montaje
# --vfs-read-chunk-size 16M    : tamaño del bloque de lectura anticipada
# --vfs-read-chunk-size-limit 2G : hasta cuánto puede crecer ese bloque
# --network-mode               : monta como unidad de red (WinFsp)
$flagsRclone = @(
    'mount', $remoto, $unidad,
    '--vfs-cache-mode', 'full',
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
Add-Content $logServidor "iniciando servidor..." -Encoding utf8
& $servidorExe *>> $logServidor
