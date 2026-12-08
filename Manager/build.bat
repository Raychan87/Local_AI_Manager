@echo off
chcp 65001 >nul
rem Baut Local_AI_Manager.exe (Windows-Fassung aus Windows\, eigenstaendig, ohne installierte .NET-Laufzeit lauffaehig)
rem und legt sie direkt in den Local_AI-Ordner. Braucht einmalig das .NET 10 SDK und Internet (NuGet).
rem Die Linux-Fassung baut build.sh (auf Linux). Mit dem Parameter "all" (von ..\build-all.bat): ohne Pause, ohne Start.
setlocal
cd /d "%~dp0"
where dotnet >nul 2>nul || (
  echo Das .NET 10 SDK fehlt: https://dotnet.microsoft.com/download/dotnet/10.0
  pause
  exit /b 1
)
echo Beende einen laufenden Local AI Manager ...
taskkill /im Local_AI_Manager.exe /f >nul 2>nul
echo Baue ...
dotnet publish Windows\Local_AI_Manager.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none ^
  -o "%~dp0Windows\bin\publish"
if errorlevel 1 (
  echo.
  echo FEHLER beim Bauen. Bitte die Meldungen oben an Claude schicken.
  if /i not "%~1"=="all" pause
  exit /b 1
)
copy /y "%~dp0Windows\bin\publish\Local_AI_Manager.exe" "%~dp0..\Local_AI_Manager.exe" >nul
rem Autostart und Desktop-Verknuepfung zieht das Programm beim Start selbst auf den neuen Pfad um
echo.
echo Fertig: %~dp0..\Local_AI_Manager.exe
if /i "%~1"=="all" exit /b 0
start "" "%~dp0..\Local_AI_Manager.exe"
pause
