@echo off
chcp 65001 >nul
rem Baut Local_AI_Translate.exe (Windows-Fassung aus Windows\, eigenstaendig, ohne installierte .NET-Laufzeit lauffaehig)
rem und legt sie direkt in den Local_AI-Ordner. Braucht einmalig das .NET 10 SDK und Internet (NuGet).
rem Die exe laeuft auch allein (z. B. auf dem Notebook): die Einstellungen liegen in %APPDATA%\Local_AI_Translate.
rem Die Linux-Fassung baut build.sh (auf Linux). Mit dem Parameter "all" (von ..\build-all.bat): ohne Pause. Gestartet wird das Programm nicht.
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
call :t "Beende einen laufenden Local AI Translate ..." "Stopping a running Local AI Translate ..."
taskkill /im Local_AI_Translate.exe /f >nul 2>nul
call :t "Baue ..." "Building ..."
dotnet publish Windows\Local_AI_Translate.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none ^
  -o "%~dp0Windows\bin\publish"
if errorlevel 1 (
  echo.
  call :t "FEHLER beim Bauen. Bitte die Meldungen oben an Claude schicken." "ERROR while building. Please send the messages above to Claude."
  if /i not "%~1"=="all" pause
  exit /b 1
)
copy /y "%~dp0Windows\bin\publish\Local_AI_Translate.exe" "%~dp0..\Local_AI_Translate.exe" >nul
echo.
call :t "Fertig: %~dp0..\Local_AI_Translate.exe" "Done: %~dp0..\Local_AI_Translate.exe"
if /i "%~1"=="all" exit /b 0
pause
exit /b 0

rem Ausgabe je nach Sprache: call :t "deutsch" "english" (Texte ohne & und ohne Anfuehrungszeichen)
:t
if defined DE echo(%~1& exit /b 0
echo(%~2
exit /b 0
