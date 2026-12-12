@echo off
chcp 65001 >nul
rem Neue Charakter-LoRA (.safetensors) auf diese Datei ziehen -> wird als Figur fuer comfy-mcp eingerichtet.
rem Sucht die Angaben auf Civitai, verschiebt die Datei nach models\loras\characters und legt characters\<name>\character.json an.
setlocal
set "PY=%~dp0..\Tools\ComfyUI\python_embeded\python.exe"
if not "%~1"=="" goto run
rem Sprache der Ausgaben: Systemsprache (Deutsch bei "de", sonst Englisch)
set "DE="
for /f %%L in ('powershell -NoProfile -Command "(Get-UICulture).TwoLetterISOLanguageName" 2^>nul') do if /i "%%L"=="de" set "DE=1"
if defined DE goto help_de
echo Simply drag a character LoRA ^(.safetensors^) onto this file.
echo Or in the Local AI Manager: ComfyUI - Characters - + LoRA file ...
pause
exit /b
:help_de
echo Charakter-LoRA ^(.safetensors^) einfach auf diese Datei ziehen.
echo Oder im Local AI Manager: ComfyUI - Figuren - + LoRA-Datei ...
pause
exit /b
:run
"%PY%" -I "%~dp0setup_character.py" %*
pause
