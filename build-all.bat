@echo off
chcp 65001 >nul
rem Baut alle drei Programme fuer Windows nacheinander (Manager, Chat, Translate) und startet danach nur den Manager (Chat und Translate nicht).
rem Ruft die build.bat der Programme mit dem Parameter "all" auf (ohne Pause, ohne Start). Beendet laufende Programme.
rem Braucht einmalig das .NET 10 SDK und Internet (NuGet). Die Linux-Fassungen baut build-all.sh (auf Linux).
setlocal
cd /d "%~dp0"
where dotnet >nul 2>nul || (
  echo Das .NET 10 SDK fehlt: https://dotnet.microsoft.com/download/dotnet/10.0
  pause
  exit /b 1
)
for %%A in (Manager Chat Translate) do (
  echo.
  echo ===== Local AI %%A =====
  call "%~dp0%%A\build.bat" all
  if errorlevel 1 (
    echo.
    echo FEHLER beim Bauen von %%A - die weiteren Programme werden nicht mehr gebaut.
    pause
    exit /b 1
  )
)
rem versions.json fuer das Release (der Manager liest daraus, ob es neue Versionen gibt; mit den exe hochladen)
powershell -NoProfile -Command "$v = [ordered]@{}; foreach ($a in 'Manager','Chat','Translate') { $v[$a.ToLower()] = ([xml](Get-Content \"$a\Directory.Build.props\")).Project.PropertyGroup.Version }; $v | ConvertTo-Json -Compress | Set-Content -Encoding ascii versions.json"
echo.
echo versions.json fuer das Release:
type versions.json
echo.
echo Alle drei Programme sind gebaut. Starte den Manager ...
start "" "%~dp0Local_AI_Manager.exe"
pause
