@echo off
chcp 65001 >nul
rem Neue Charakter-LoRA (.safetensors) auf diese Datei ziehen -> wird als Figur fuer comfy-mcp eingerichtet.
rem Sucht die Angaben auf Civitai, verschiebt die Datei nach models\loras\characters und legt characters\<name>\character.json an.
set "PY=%~dp0..\Tools\ComfyUI\python_embeded\python.exe"
if "%~1"=="" (
  echo Charakter-LoRA ^(.safetensors^) einfach auf diese Datei ziehen.
  echo Oder im Local AI Manager: Bilder ^& Rezepte - Figuren - + LoRA einrichten
  pause
  exit /b
)
"%PY%" -I "%~dp0setup_character.py" %*
pause
