' ============================================================================
' iniciar-silencioso.vbs — Lanza iniciar.ps1 sin que aparezca ninguna ventana.
'
' POR QUÉ EXISTE:
' La tarea programada corre cada 5 minutos en la sesión interactiva del usuario
' (LogonType = Interactive, imprescindible: rclone monta X: dentro de una sesión
' y las letras de unidad NO se comparten entre sesiones — si la tarea corriera
' en la sesión 0, la app MyCinema no vería la unidad).
'
' El problema es que ejecutar powershell.exe directamente hace parpadear una
' consola cada 5 minutos. El parámetro -WindowStyle Hidden no lo evita: Windows
' crea la ventana ANTES de que PowerShell pueda ocultarse a sí mismo.
'
' wscript.exe no tiene consola propia, así que lanza PowerShell con estilo de
' ventana 0 (oculta) y no parpadea nada.
'
' Se usa desde instalar-tarea.ps1; no hace falta ejecutarlo a mano.
' ============================================================================

Dim sh, carpeta, script, comando

Set sh = CreateObject("WScript.Shell")

' Ruta del .ps1 hermano, para no depender del directorio de trabajo.
carpeta = Left(WScript.ScriptFullName, InStrRev(WScript.ScriptFullName, "\"))
script  = carpeta & "iniciar.ps1"

comando = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File """ & script & """"

' 0 = ventana oculta.  False = no esperar a que termine.
sh.Run comando, 0, False
