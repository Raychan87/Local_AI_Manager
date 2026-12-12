@echo off
chcp 65001 >nul
setlocal
set "PY=%~dp0..\Tools\ComfyUI\python_embeded\python.exe"
set "PBN=%~dp0custom_nodes\comfyui-paint-by-numbers"
if not "%~1"=="" goto run
rem Sprache der Ausgaben: Systemsprache (Deutsch bei "de", sonst Englisch)
set "DE="
for /f %%L in ('powershell -NoProfile -Command "(Get-UICulture).TwoLetterISOLanguageName" 2^>nul') do if /i "%%L"=="de" set "DE=1"
if defined DE goto help_de
echo Simply drag images onto this file.
echo.
echo With options in the command prompt:
echo   paint-by-numbers.bat image.png --colors 24 --detail very_fine
echo   paint-by-numbers.bat image.png --palette "%PBN%\palettes\acrylic-24-example.json"
echo   paint-by-numbers.bat image.png --paper A3 --orientation landscape --lines off
echo Paper: A5, A4, A3   Orientation: auto, portrait, landscape
echo Detail: coarse, medium, fine, very_fine   Colors: default 20
pause
exit /b
:help_de
echo Bilder einfach auf diese Datei ziehen.
echo.
echo Mit Optionen in der Eingabeaufforderung:
echo   paint-by-numbers.bat bild.png --colors 24 --detail very_fine
echo   paint-by-numbers.bat bild.png --palette "%PBN%\palettes\acrylic-24-example.json"
echo   paint-by-numbers.bat bild.png --paper A3 --orientation landscape --lines off
echo Papier: A5, A4, A3   Ausrichtung: auto, portrait ^(hoch^), landscape ^(quer^)
echo Detail: coarse, medium, fine, very_fine ^(auch grob, mittel, fein, sehr-fein^)   Farben: Standard 20
pause
exit /b
:run
"%PY%" -I "%PBN%\paint_by_numbers.py" %*
pause
