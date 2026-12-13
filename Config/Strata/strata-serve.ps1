# strata-serve.ps1
# Zwischenstueck fuer llama-swap: startet Strata im Hintergrund und bleibt offen,
# solange der Server antwortet. llama-swap beendet Strata ueber cmdStop (strata launch --stop).
param(
    [int]$Port = 8081,
    [string]$Preset = "Q4",
    # Kontext (z. B. 64k, 128k oder Token-Zahl); "preset" = so wie im Strata-Preset gespeichert
    [string]$Context = "128k",
    # Zusatzeinstellungen fuer strata launch (--set), kommagetrennt; "none" = keine (nur das Preset)
    [string]$Set = "conversation-cache-mib=2048,resident-budget-gib=38",
    # Speicherformat des Kontexts (--kv), z. B. int8 (halber Platz, minimal andere Antworten); leer = Vorgabe des Presets
    [string]$Kv = "",
    # Drafting fest vorgeben (z. B. dflash2), dann misst Strata nicht bei jedem Start neu; leer = Strata entscheidet
    [string]$Drafting = "",
    # Normales Zeitlimit fuer den ganzen Start (strata launch + bis der Server antwortet). Bei Engine-Update, Tuning
    # oder Download gilt es nicht (dann begrenzt nur healthCheckTimeout von llama-swap, 2 Stunden).
    [int]$StartTimeoutSec = 900
)

$ErrorActionPreference = 'Stop'
# Protokoll je Preset in Local_AI\Data\Logs (Skript liegt in Local_AI\Config\Strata), wird fortgeschrieben
$logs = Join-Path $PSScriptRoot '..\..\Data\Logs'
New-Item -ItemType Directory -Force $logs | Out-Null
Start-Transcript -Path (Join-Path $logs "strata-serve-$Preset.log") -Append | Out-Null
function Zeit { (Get-Date).ToString("HH:mm:ss") }
Write-Host "$(Zeit) ===== Start: Port $Port, Preset $Preset, Kontext $Context"
$url = "http://127.0.0.1:$Port/v1/models"
# Lokale Abfragen nie ueber den System-Proxy schicken (der kennt 127.0.0.1 nicht oder antwortet mit 503)
[System.Net.WebRequest]::DefaultWebProxy = New-Object System.Net.WebProxy

# Strata starten (--no-tui kehrt sofort zurueck, der Server laeuft weiter).
# --restart ersetzt einen Strata-Server, der noch mit anderen Einstellungen laeuft.
$strataArgs = @('launch', '--preset', $Preset, '--port', $Port)
if ($Context -and $Context -ne 'preset') { $strataArgs += @('--context', $Context) }
if ($Set -and $Set -ne 'none') {
    foreach ($s in ($Set -split ',')) { if ($s.Trim()) { $strataArgs += @('--set', $s.Trim()) } }
}
if ($Kv) { $strataArgs += @('--kv', $Kv) }
if ($Drafting) { $strataArgs += @('--drafting', $Drafting) }
$strataArgs += @('--no-tui', '--restart')
Write-Host ("strata " + ($strataArgs -join ' '))
$begin = Get-Date
# Lange Schritte von strata launch: dann kein eigenes Zeitlimit (Engine-Update, Tuning, Modell- oder Draft-Download)
$longPattern = '^(Downloading the engine|Unpacking |Test-starting the engine|Tuning for the best speed|Measuring your current settings|Trying|Getting .* ready|Updating the draft layer|MTP draft layer|fetching|Preparing the draft layer)'
$long = $false
function Stop-Start([string]$why) {
    $ErrorActionPreference = 'Continue'   # Fehlerausgabe von strata darf das Beenden nicht abbrechen
    Write-Host "$(Zeit) $why Wird beendet."
    & strata launch --stop 2>&1 | ForEach-Object { Write-Host "$_" }
    exit 1
}

# strata launch laufen lassen und die Ausgabe Zeile fuer Zeile mitlesen (landet so im Protokoll); dabei das Zeitlimit pruefen
$quoted = ($strataArgs | ForEach-Object { $a = "$_"; if ($a -match '\s') { '"' + $a + '"' } else { $a } }) -join ' '
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = 'cmd.exe'
$psi.Arguments = '/d /s /c "strata ' + $quoted + ' 2>&1"'
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardOutput = $true
$psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
$proc = [System.Diagnostics.Process]::Start($psi)
$next = $proc.StandardOutput.ReadLineAsync()
while ($true) {
    if ($next.Wait(1000)) {
        $line = $next.Result
        if ($null -eq $line) { break }
        Write-Host $line
        if (-not $long -and $line.Trim() -match $longPattern) {
            $long = $true
            Write-Host "$(Zeit) Langer Schritt (Update/Tuning/Download): eigenes Zeitlimit aus."
        }
        $next = $proc.StandardOutput.ReadLineAsync()
    }
    elseif ($proc.HasExited) { break }   # beendet, nichts mehr in der Leitung (falls ein Hintergrundprozess sie offen haelt)
    if (-not $long -and ((Get-Date) - $begin).TotalSeconds -gt $StartTimeoutSec) {
        try { & taskkill /T /F /PID $proc.Id 2>&1 | Out-Null } catch { }
        Stop-Start "Strata ist nach $StartTimeoutSec Sekunden nicht gestartet."
    }
}
$proc.WaitForExit()
$code = $proc.ExitCode
if ($code -ne 0) {
    Write-Host "$(Zeit) Strata konnte nicht gestartet werden (Exitcode $code)."
    exit $code
}

# Warten, bis das Modell geladen ist (dauert 1-3 Minuten); dasselbe Zeitlimit ab Beginn, ausser nach einem langen Schritt
while ($true) {
    try {
        Invoke-RestMethod $url -TimeoutSec 5 | Out-Null
        break
    } catch {
        if (-not $long -and ((Get-Date) - $begin).TotalSeconds -gt $StartTimeoutSec) {
            Stop-Start "Strata antwortet nach $StartTimeoutSec Sekunden nicht."
        }
        Start-Sleep -Seconds 3
    }
}
Write-Host "$(Zeit) Strata laeuft auf Port $Port."

# Offen bleiben, solange Strata antwortet. Faellt der Server aus, endet das Skript,
# damit llama-swap merkt, dass Strata nicht mehr laeuft.
$fehler = 0
while ($true) {
    Start-Sleep -Seconds 10
    try {
        Invoke-RestMethod $url -TimeoutSec 10 | Out-Null
        $fehler = 0
    } catch {
        $fehler++
        Write-Host "$(Zeit) Strata antwortet nicht ($fehler/3): $($_.Exception.Message)"
        if ($fehler -ge 3) {
            Write-Host "$(Zeit) Strata antwortet nicht mehr - Skript endet, llama-swap sieht das Modell als beendet."
            exit 1
        }
    }
}
