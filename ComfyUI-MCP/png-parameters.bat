@echo off
chcp 65001 >nul
rem Erzeugungsdaten (Text-Eintrag "parameters", A1111-Format) in vorhandene Bilder schreiben.
rem Ohne Angabe: Bilder-Ordner des Bild-MCP und die Bilder des Local AI Chat. Bilder oder Ordner lassen sich auch daraufziehen.
rem Die Bildpunkte bleiben unberuehrt, Bilder mit dem Eintrag werden uebersprungen.
setlocal
set "PY=%~dp0..\Tools\ComfyUI\python_embeded\python.exe"
"%PY%" -I "%~dp0png_parameters.py" %*
pause
