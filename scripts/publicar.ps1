# =============================================================================
# publicar.ps1 — Compila en Release y reinicia el servidor, en el orden correcto.
#
# El orden NO es negociable: mientras el servidor corre, tiene tomado
# publish\MyCinemaServer.dll y `dotnet publish` falla con MSB3021 ("el archivo
# se ha bloqueado por: MyCinemaServer"). Peor aún, si la tarea se reinicia tras
# un publish fallido, vuelve a levantar el BINARIO VIEJO sin avisar de nada.
#
#   detener  ->  publicar  ->  arrancar
# =============================================================================

$ErrorActionPreference = 'Stop'

$raiz = Split-Path $PSScriptRoot -Parent

Write-Host "1/3  Deteniendo..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'detener.ps1')
Start-Sleep -Seconds 2

Write-Host "2/3  Publicando..." -ForegroundColor Cyan
Push-Location $raiz
try {
    dotnet publish -c Release -o publish --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish falló con código $LASTEXITCODE" }
} finally { Pop-Location }

Write-Host "3/3  Arrancando..." -ForegroundColor Cyan
Start-ScheduledTask -TaskName 'MyCinemaServer'
Start-Sleep -Seconds 10

# Comprobar que quedó realmente arriba y no murió al enlazar el puerto.
try {
    # /api/* ahora exige sesión (401 sin login), así que se comprueba la raíz:
    # la pantalla de login es pública y responde 200 si el servidor está arriba.
    $r = Invoke-WebRequest -Uri 'http://localhost:5089/' -UseBasicParsing -TimeoutSec 10
    Write-Host "OK: el servidor responde ($($r.StatusCode))." -ForegroundColor Green
} catch {
    Write-Warning "La API no responde. Revisa logs\servidor.out.log"
}

Get-Content (Join-Path $raiz 'logs\servidor.out.log') -ErrorAction SilentlyContinue |
    Select-String -Pattern 'URL ' | ForEach-Object { "  " + $_.Line.Trim() }
