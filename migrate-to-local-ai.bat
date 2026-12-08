@echo off
chcp 65001 >nul
rem Einmaliger Umzug nach der Umbenennung "Local KI" -> "Local AI" (Windows). Liegt im Local_AI-Ordner neben den exe.
rem   %APPDATA%\Local_KI_Manager, \Local_KI_Chat, \Local_KI_Translate, \LokalKI und %LOCALAPPDATA%\Local_KI_Chat,
rem   \Local_KI_Translate  ->  %APPDATA%\Local_AI\Manager, \Chat, \Translate, \Config (kopieren, danach alte Ordner loeschen)
rem   Autostart-Eintraege, Explorer-Menue "Mit Local AI uebersetzen" und Desktop-Verknuepfung auf die neuen exe umstellen,
rem   alte exe (Local_KI_*.exe) loeschen. Danach build-all.bat starten bzw. die neuen exe aus dem Release hierher legen.
setlocal EnableExtensions
cd /d "%~dp0"
set "NEW=%APPDATA%\Local_AI"
set "FAILED="

echo ===== Umzug Local KI -^> Local AI =====
echo.

rem ---- 1. Laufende Programme beenden (sonst sind Dateien gesperrt)
set "RUNNING="
for %%P in (Local_KI_Manager Local_KI_Chat Local_KI_Translate Local_AI_Manager Local_AI_Chat Local_AI_Translate) do (
  tasklist /fi "imagename eq %%P.exe" 2>nul | find /i "%%P.exe" >nul && (
    echo Laeuft noch: %%P
    set "RUNNING=1"
  )
)
if defined RUNNING (
  echo.
  choice /c JN /m "Diese Programme jetzt beenden"
  if errorlevel 2 (
    echo Abgebrochen. Bitte die Programme beenden und das Skript erneut starten.
    pause
    exit /b 1
  )
  for %%P in (Local_KI_Manager Local_KI_Chat Local_KI_Translate Local_AI_Manager Local_AI_Chat Local_AI_Translate) do taskkill /im %%P.exe /f >nul 2>nul
  timeout /t 2 /nobreak >nul
)

rem ---- 2. Ordner umziehen
echo Ordner:
call :move "%APPDATA%\Local_KI_Manager" "%NEW%\Manager"
call :move "%APPDATA%\Local_KI_Chat" "%NEW%\Chat"
call :move "%LOCALAPPDATA%\Local_KI_Chat" "%NEW%\Chat"
call :move "%APPDATA%\Local_KI_Translate" "%NEW%\Translate"
call :move "%LOCALAPPDATA%\Local_KI_Translate" "%NEW%\Translate"
call :move "%APPDATA%\LokalKI" "%NEW%\Config"

rem ---- 3. Autostart (HKCU\...\Run)
echo.
echo Autostart:
set "RUN=HKCU\Software\Microsoft\Windows\CurrentVersion\Run"
reg query "%RUN%" /v Local_KI_Manager >nul 2>nul && (
  reg add "%RUN%" /v Local_AI_Manager /t REG_SZ /d "\"%~dp0Local_AI_Manager.exe\"" /f >nul
  reg delete "%RUN%" /v Local_KI_Manager /f >nul
  echo   Manager umgestellt
)
reg query "%RUN%" /v Local_KI_Translate >nul 2>nul && (
  reg add "%RUN%" /v Local_AI_Translate /t REG_SZ /d "\"%~dp0Local_AI_Translate.exe\" --tray" /f >nul
  reg delete "%RUN%" /v Local_KI_Translate /f >nul
  echo   Translate umgestellt
)

rem ---- 4. Explorer-Menue: alte Eintraege loeschen; ist es an, den PDF-Eintrag neu setzen
rem      (Translate ergaenzt beim naechsten Start die uebrigen Dateitypen selbst)
echo.
echo Explorer-Menue:
set "SFA=HKCU\Software\Classes\SystemFileAssociations"
set "MENU="
reg query "%SFA%\.pdf\shell\LocalKITranslate" >nul 2>nul && set "MENU=1"
for %%E in (.pdf .docx .doc .odt .txt .md .markdown .adoc .asciidoc .asc) do reg delete "%SFA%\%%E\shell\LocalKITranslate" /f >nul 2>nul
if defined MENU (
  reg add "%SFA%\.pdf\shell\LocalAITranslate" /v MUIVerb /t REG_SZ /d "Mit Local AI übersetzen" /f >nul
  reg add "%SFA%\.pdf\shell\LocalAITranslate\command" /ve /t REG_SZ /d "\"%~dp0Local_AI_Translate.exe\" --translate \"%%1\"" /f >nul
  echo   umgestellt
) else echo   nicht eingerichtet

rem ---- 5. Desktop-Verknuepfung
echo.
echo Desktop-Verknuepfung:
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$d=[Environment]::GetFolderPath('Desktop'); $old=Join-Path $d 'Local KI Manager.lnk';" ^
  "if (Test-Path $old) { $s=(New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $d 'Local AI Manager.lnk'));" ^
  "$s.TargetPath='%~dp0Local_AI_Manager.exe'; $s.WorkingDirectory='%~dp0'.TrimEnd('\'); $s.IconLocation='%~dp0Local_AI_Manager.exe,0';" ^
  "$s.Description='Local AI Manager im Infobereich (Tray)'; $s.Save(); Remove-Item $old; '  umgestellt' } else { '  nicht vorhanden' }"

rem ---- 6. Dateien im Local_AI-Ordner
echo.
echo Local_AI-Ordner:
if exist "Tools\llama.cpp\local-ki-variante.txt" (
  move /y "Tools\llama.cpp\local-ki-variante.txt" "Tools\llama.cpp\local-ai-variante.txt" >nul
  echo   Tools\llama.cpp\local-ai-variante.txt umbenannt
)
rem config.yaml: Markierungen "# --- vom Local KI Manager ..." umstellen, sonst findet der Manager seine Abschnitte nicht
rem (Sicherung wie beim Manager in Data\Backup\config; UTF-8 ohne BOM, Zeilenenden bleiben)
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$p='Config\llama-swap\config.yaml'; if (Test-Path $p) { $t=[IO.File]::ReadAllText($p); $n=$t.Replace('Local KI ','Local AI ');" ^
  "if ($n -ne $t) { $b='Data\Backup\config'; New-Item -ItemType Directory -Force $b | Out-Null;" ^
  "Copy-Item $p (Join-Path $b ('config.yaml.bak-migrate-'+(Get-Date -Format yyyyMMdd-HHmmss)));" ^
  "[IO.File]::WriteAllText($p,$n,(New-Object Text.UTF8Encoding($false))); '  Config\llama-swap\config.yaml: Markierungen umgestellt' } }"
for %%X in (Local_KI_Manager.exe Local_KI_Chat.exe Local_KI_Translate.exe) do if exist "%%X" (
  del /f "%%X" && echo   %%X geloescht
)

echo.
if defined FAILED (
  echo Fertig, aber nicht alles hat geklappt - siehe Meldungen oben.
) else (
  echo Fertig.
)
echo Jetzt build-all.bat starten oder die neuen exe aus dem Release in diesen Ordner legen.
pause
exit /b 0

rem ---- Ordner %1 nach %2 kopieren, danach %1 loeschen (bei Fehler bleibt %1)
:move
if not exist "%~1\" (
  echo   %~1 - nicht vorhanden
  exit /b 0
)
robocopy "%~1" "%~2" /E /COPY:DAT /R:1 /W:1 /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (
  echo   FEHLER beim Kopieren von %~1 - der alte Ordner bleibt
  set "FAILED=1"
  exit /b 0
)
rmdir /s /q "%~1"
if exist "%~1\" (
  echo   %~1 kopiert, aber nicht ganz geloescht - bitte von Hand loeschen
  set "FAILED=1"
) else (
  echo   %~1 -^> %~2
)
exit /b 0
