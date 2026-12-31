# =============================================================================
# instalar-tarea.ps1 — Registra iniciar.ps1 como tarea programada al iniciar
# sesión, para no tener que abrir dos terminales cada vez.
#
# EJECUTAR A MANO Y CON CRITERIO: crea configuración persistente en el sistema.
# Para deshacerlo:  Unregister-ScheduledTask -TaskName 'MyCinemaServer' -Confirm:$false
#
# Se registra "al iniciar sesión" y no "al arrancar el equipo" a propósito:
# rclone monta X: dentro de una sesión de usuario, y las letras de unidad en
# Windows son POR SESIÓN. Una tarea que corriera sin sesión iniciada crearía la
# X: en otra sesión y el servidor no la vería.
#
# Consecuencia asumida: si el PC se reinicia (p. ej. por Windows Update) el
# servidor no vuelve hasta que alguien inicie sesión. Resolverlo requiere o bien
# inicio de sesión automático (guarda la contraseña en el registro) o bien
# montar en una carpeta NTFS en vez de una letra. Ambas son un paso posterior.
# =============================================================================

$ErrorActionPreference = 'Stop'

# Conserva el nombre original a propósito: con otro nombre quedarían DOS tareas
# (la ya instalada y la nueva) peleando por el puerto 5089.
$nombre  = 'MyCinemaServer'
$script  = Join-Path $PSScriptRoot 'iniciar.ps1'
$lanzador = Join-Path $PSScriptRoot 'iniciar-silencioso.vbs'

if (-not (Test-Path $script))   { throw "No se encuentra $script" }
if (-not (Test-Path $lanzador)) { throw "No se encuentra $lanzador" }

if (Get-ScheduledTask -TaskName $nombre -ErrorAction SilentlyContinue) {
    Write-Host "La tarea '$nombre' ya existe. Se reemplaza." -ForegroundColor Yellow
    Unregister-ScheduledTask -TaskName $nombre -Confirm:$false
}

# Se lanza con wscript, no con powershell.exe directamente.
#
# La tarea corre en la sesión interactiva (obligatorio: rclone monta X: dentro
# de una sesión y las letras de unidad no se comparten entre sesiones). Eso
# hacía parpadear una consola cada 5 minutos: -WindowStyle Hidden no lo evita
# porque Windows crea la ventana antes de que PowerShell pueda ocultarse.
# wscript.exe no tiene consola propia y lanza PowerShell ya oculto.
$accion = New-ScheduledTaskAction `
    -Execute 'wscript.exe' `
    -Argument "`"$lanzador`""

# DOS disparadores, por razones distintas:
#  1. Al iniciar sesión: el caso normal.
#  2. Repetido cada 5 minutos: el vigilante. iniciar.ps1 no hace nada si el
#     servidor ya responde, así que esto solo levanta lo que esté caído sin
#     cortar una película en curso.
#
# El segundo existe porque depender de un único evento es frágil: el disparador
# de inicio de sesión NO se activa si Windows tiene el Inicio rápido puesto
# (apagar hiberna la sesión en vez de cerrarla, y al encender no hay logon),
# ni cubre que el proceso se caiga solo.
$alIniciarSesion = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME

$vigilante = New-ScheduledTaskTrigger -Once -At (Get-Date).Date `
    -RepetitionInterval (New-TimeSpan -Minutes 5)

$disparador = @($alIniciarSesion, $vigilante)

# Sin límite de duración: es un servicio, no una tarea que termina.
# Se permite en batería para no cortar el streaming si es un portátil.
$opciones = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -MultipleInstances IgnoreNew

Register-ScheduledTask `
    -TaskName $nombre `
    -Action $accion `
    -Trigger $disparador `
    -Settings $opciones `
    -Description 'Monta rclone (X:) y levanta AlmacineServer al iniciar sesión.' | Out-Null

Write-Host "Tarea '$nombre' registrada." -ForegroundColor Green
Write-Host "Probarla ahora sin reiniciar:  Start-ScheduledTask -TaskName '$nombre'"
Write-Host "Ver su estado:                 Get-ScheduledTask -TaskName '$nombre'"
Write-Host "Detenerla:                     Stop-ScheduledTask  -TaskName '$nombre'"
Write-Host "Logs en:                       $(Join-Path $PSScriptRoot '..\logs')"
