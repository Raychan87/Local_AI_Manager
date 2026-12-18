@echo off
rem Einmalige Umstellung des Chats auf Bereiche (Chat ab Stufe 1 der neuen Seitenleiste, nur Windows):
rem   Zentralen Work und Privat -> Bereiche "work" und "private" in areas.json (Chats behalten ihren Bereich),
rem   Anonym -> Frei (nichts zu tun), Projekte bleiben (alte Projekte ohne Bereich bekommen ihn aus "useCentral").
rem Vorher wird eine Sicherung von settings.json und projects.json angelegt. Der Chat muss beendet sein.
rem Aufruf: migrate-areas.bat [Datenordner]   (ohne Angabe: %APPDATA%\Local_AI\Chat; mit Angabe: wie --data der exe)
rem Der eigentliche Teil ist PowerShell und steht unten nach der Marke; die Batch-Datei startet ihn nur.
rem Bis zur Marke nur ASCII: cmd liest die Datei sonst falsch (Umlaute verschieben die Zeilen).
setlocal
set "LAI_DATA=%~1"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = Get-Content -LiteralPath '%~f0' -Raw -Encoding UTF8; $m = '#' + 'PS-START'; iex $s.Substring($s.LastIndexOf($m))"
set "RC=%errorlevel%"
pause
exit /b %RC%

#PS-START
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$de = (Get-UICulture).TwoLetterISOLanguageName -eq 'de'
function Say([string]$deText, [string]$enText) { if ($de) { Write-Host $deText } else { Write-Host $enText } }
$utf8 = New-Object System.Text.UTF8Encoding $false
function Write-Json([string]$path, $value) {
    $tmp = $path + '.tmp'
    [IO.File]::WriteAllText($tmp, (ConvertTo-Json -InputObject $value -Depth 20), $utf8)
    Move-Item -LiteralPath $tmp -Destination $path -Force
}

Say '===== Local AI Chat: Umstellung auf Bereiche =====' '===== Local AI Chat: switch to areas ====='
Write-Host ''

# ---- 1. Chat muss beendet sein (sonst überschreibt er die Dateien beim Beenden)
if (Get-Process -Name 'Local_AI_Chat' -ErrorAction SilentlyContinue) {
    Say 'Der Chat läuft noch. Bitte beenden und das Skript erneut starten.' 'The chat is still running. Please close it and start the script again.'
    exit 1
}

# ---- 2. Datenordner
$data = if ($env:LAI_DATA) { [IO.Path]::GetFullPath($env:LAI_DATA) } else { Join-Path $env:APPDATA 'Local_AI\Chat' }
$settingsFile = Join-Path $data 'settings.json'
$projectsFile = Join-Path $data 'projects.json'
$areasFile = Join-Path $data 'areas.json'
$hub = Join-Path $data 'hub'
Say "Datenordner: $data" "Data folder: $data"
if (-not (Test-Path -LiteralPath $settingsFile)) {
    Say 'Keine settings.json gefunden – nichts umzustellen.' 'No settings.json found – nothing to switch.'
    exit 1
}
if (Test-Path -LiteralPath $areasFile) {
    Say 'areas.json gibt es schon – die Umstellung ist bereits erledigt. Nichts geändert.' 'areas.json already exists – the switch is already done. Nothing changed.'
    exit 0
}

# ---- 3. Sicherung
$backup = Join-Path $data ('backup-areas-' + (Get-Date -Format 'yyyy-MM-dd_HH-mm-ss'))
New-Item -ItemType Directory -Path $backup | Out-Null
Copy-Item -LiteralPath $settingsFile -Destination $backup
if (Test-Path -LiteralPath $projectsFile) { Copy-Item -LiteralPath $projectsFile -Destination $backup }
Say "Sicherung: $backup" "Backup: $backup"

# ---- 4. Bisherige Ordner der Zentralen
$settings = Get-Content -LiteralPath $settingsFile -Raw -Encoding UTF8 | ConvertFrom-Json
$workFolder = "$($settings.WorkFolder)".Trim()
$privateFolder = "$($settings.PrivateFolder)".Trim()
if ($privateFolder -eq '' -and "$($settings.CentralFolder)".Trim() -ne '') { $privateFolder = "$($settings.CentralFolder)".Trim() }

# Sehr alte Fassung: die eine Zentrale lag direkt in hub\ -> nach hub\private (hub\.agents und hub\.claude bleiben: allgemeine Skills)
$hubPrivate = Join-Path $hub 'private'
if ($privateFolder -eq '' -and (Test-Path -LiteralPath $hub) -and -not (Test-Path -LiteralPath $hubPrivate)) {
    $keep = @('.agents', '.claude', 'work', 'private')
    $old = @(Get-ChildItem -LiteralPath $hub -Force | Where-Object { $keep -notcontains $_.Name })
    if ($old.Count -gt 0) {
        New-Item -ItemType Directory -Path $hubPrivate | Out-Null
        foreach ($e in $old) { Move-Item -LiteralPath $e.FullName -Destination (Join-Path $hubPrivate $e.Name) }
        Say "Alte Zentrale nach $hubPrivate verschoben ($($old.Count) Einträge)." "Old hub moved to $hubPrivate ($($old.Count) entries)."
    }
}

# ---- 5. Projekte aus der Zeit vor Work/Privat: Bereich aus useCentral (an = Privat, aus = ohne Bereich)
$projects = @()
# ForEach-Object zerlegt das Array (Windows PowerShell 5.1 gibt ConvertFrom-Json-Arrays sonst als ein Objekt weiter)
if (Test-Path -LiteralPath $projectsFile) { $projects = @(Get-Content -LiteralPath $projectsFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ }) }
$changedProjects = 0
foreach ($p in $projects) {
    if ($null -eq $p.hub -or "$($p.hub)" -eq '') {
        $hubValue = if ($p.PSObject.Properties.Name -contains 'useCentral' -and $p.useCentral -eq $false) { 'anonymous' } else { 'private' }
        $p | Add-Member -NotePropertyName hub -NotePropertyValue $hubValue -Force
        $changedProjects++
    }
    if ($p.PSObject.Properties.Name -contains 'useCentral') { $p.PSObject.Properties.Remove('useCentral') }
}
if ($projects.Count -gt 0) { Write-Json $projectsFile $projects }

# ---- 6. Welche Bereiche gebraucht werden: eigener Ordner, Standardordner vorhanden oder von Chats/Projekten genutzt
$used = @{ work = 0; private = 0 }
$chats = Join-Path $data 'chats'
if (Test-Path -LiteralPath $chats) {
    foreach ($f in Get-ChildItem -LiteralPath $chats -Filter '*.json' -File) {
        $m = [regex]::Match([IO.File]::ReadAllText($f.FullName), '"Hub"\s*:\s*"(work|private)"')
        if ($m.Success) { $used[$m.Groups[1].Value]++ }
    }
}
foreach ($p in $projects) { if ($used.ContainsKey("$($p.hub)")) { $used["$($p.hub)"]++ } }

$areas = @()
foreach ($a in @(
    @{ id = 'work'; name = 'Work'; icon = '💼'; folder = $workFolder },
    @{ id = 'private'; name = $(if ($de) { 'Privat' } else { 'Private' }); icon = '🏠'; folder = $privateFolder })) {
    $default = Join-Path $hub $a.id
    if ($a.folder -ne '' -or (Test-Path -LiteralPath $default) -or $used[$a.id] -gt 0) {
        # Bisheriges Verhalten bleibt: externe Anbieter erlaubt, KI schreibt ihr Wissen selbst (änderbar in den Einstellungen)
        $areas += [ordered]@{ id = $a.id; name = $a.name; icon = $a.icon; path = $a.folder; external = $true; memoryAuto = $true }
        $where = if ($a.folder -ne '') { $a.folder } else { $default }
        Say "Bereich $($a.icon) $($a.name): $where ($($used[$a.id]) Chats/Projekte)" "Area $($a.icon) $($a.name): $where ($($used[$a.id]) chats/projects)"
    }
}
Write-Json $areasFile $areas

Write-Host ''
if ($changedProjects -gt 0) { Say "$changedProjects Projekt(e) aus alter Zeit haben jetzt einen Bereich." "$changedProjects old project(s) now have an area." }
# Typografische Anführungszeichen wertet PowerShell als Stringende, daher hier gerade
$n = $areas.Count
Say ('Fertig: ' + $n + ' Bereich(e) angelegt. Anonyme Chats stehen jetzt unter "Frei".') ('Done: ' + $n + ' area(s) created. Anonymous chats are now under "Free".')
Say 'Zurück: areas.json löschen und die Dateien aus der Sicherung zurückkopieren.' 'Undo: delete areas.json and copy the files back from the backup.'
exit 0
