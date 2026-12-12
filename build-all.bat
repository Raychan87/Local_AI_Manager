@echo off
chcp 65001 >nul
rem Baut alle drei Programme fuer Windows nacheinander (Manager, Chat, Translate) und startet danach nur den Manager (Chat und Translate nicht).
rem Ruft die build.bat der Programme mit dem Parameter "all" auf (ohne Pause, ohne Start). Beendet laufende Programme.
rem Braucht einmalig das .NET 10 SDK und Internet (NuGet). Die Linux-Fassungen baut build-all.sh (auf Linux).
setlocal
cd /d "%~dp0"
rem Sprache der Ausgaben: Systemsprache (Deutsch bei "de", sonst Englisch)
set "DE="
for /f %%L in ('powershell -NoProfile -Command "(Get-UICulture).TwoLetterISOLanguageName" 2^>nul') do if /i "%%L"=="de" set "DE=1"
where dotnet >nul 2>nul || (
  call :t "Das .NET 10 SDK fehlt: https://dotnet.microsoft.com/download/dotnet/10.0" "The .NET 10 SDK is missing: https://dotnet.microsoft.com/download/dotnet/10.0"
  pause
  exit /b 1
)
for %%A in (Manager Chat Translate) do (
  echo.
  echo ===== Local AI %%A =====
  call "%~dp0%%A\build.bat" all
  if errorlevel 1 (
    echo.
    call :t "FEHLER beim Bauen von %%A - die weiteren Programme werden nicht mehr gebaut." "ERROR while building %%A - the remaining programs are not built."
    pause
    exit /b 1
  )
)
rem versions.json fuer das Release (der Manager liest daraus, ob es neue Versionen gibt; mit den exe hochladen)
powershell -NoProfile -Command "$v = [ordered]@{}; foreach ($a in 'Manager','Chat','Translate') { $v[$a.ToLower()] = ([xml](Get-Content \"$a\Directory.Build.props\")).Project.PropertyGroup.Version }; $v | ConvertTo-Json -Compress | Set-Content -Encoding ascii versions.json"
echo.
call :t "versions.json fuer das Release:" "versions.json for the release:"
type versions.json
echo.
call :t "Alle drei Programme sind gebaut. Starte den Manager ..." "All three programs are built. Starting the Manager ..."
start "" "%~dp0Local_AI_Manager.exe"
pause
exit /b 0

rem Ausgabe je nach Sprache: call :t "deutsch" "english" (Texte ohne & und ohne Anfuehrungszeichen)
:t
if defined DE echo(%~1& exit /b 0
echo(%~2
exit /b 0
