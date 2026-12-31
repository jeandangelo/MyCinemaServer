# =============================================================================
# detener.ps1 — Baja el servidor y (opcionalmente) el montaje rclone.
#
# Existe porque Stop-ScheduledTask NO garantiza matar al servidor: el exe es
# nieto de la tarea (tarea -> powershell -> servidor) y el árbol de procesos no
# siempre se termina completo, dejando el puerto 5089 tomado.
#
#   .\detener.ps1              baja solo el servidor (X: sigue montada)
#   .\detener.ps1 -ConRclone   baja además el montaje rclone
# =============================================================================

param([switch]$ConRclone)

$ErrorActionPreference = 'Stop'

# La tarea primero: si no, se relanzaría sola al terminar el proceso hijo.
if (Get-ScheduledTask -TaskName 'MyCinemaServer' -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName 'MyCinemaServer' -ErrorAction SilentlyContinue
    Write-Host "Tarea detenida."
}

# Los dos nombres: antes del cambio a Almacine el exe era MyCinemaServer.exe.
$srv = Get-Process -Name 'AlmacineServer', 'MyCinemaServer' -ErrorAction SilentlyContinue
if ($srv) {
    $srv | Stop-Process -Force
    Write-Host "Servidor detenido (PID $($srv.Id -join ', '))."
} else {
    Write-Host "El servidor no estaba corriendo."
}

if ($ConRclone) {
    $rc = Get-Process -Name 'rclone' -ErrorAction SilentlyContinue
    if ($rc) {
        $rc | Stop-Process -Force
        Write-Host "rclone detenido: X: queda desmontada."
    } else {
        Write-Host "rclone no estaba corriendo."
    }
}

# Verificación: que el puerto quedó libre de verdad.
$ocupado = Get-NetTCPConnection -LocalPort 5089 -State Listen -ErrorAction SilentlyContinue
if ($ocupado) {
    Write-Warning "El puerto 5089 sigue ocupado por el PID $($ocupado.OwningProcess)."
} else {
    Write-Host "Puerto 5089 libre." -ForegroundColor Green
}
