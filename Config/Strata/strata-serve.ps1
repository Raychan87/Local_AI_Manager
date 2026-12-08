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
    [int]$StartTimeoutSec = 300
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
# Ausgabe von Strata mitschreiben (landet so im Protokoll). Fehlerausgabe darf das Skript nicht abbrechen.
$ErrorActionPreference = 'Continue'
& strata @strataArgs 2>&1 | ForEach-Object { Write-Host "$_" }
$code = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($code -ne 0) {
    Write-Host "$(Zeit) Strata konnte nicht gestartet werden (Exitcode $code)."
    exit $code
}

# Warten, bis das Modell geladen ist (dauert 1-3 Minuten).
$deadline = (Get-Date).AddSeconds($StartTimeoutSec)
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        Invoke-RestMethod $url -TimeoutSec 5 | Out-Null
        $ready = $true
        break
    } catch {
        Start-Sleep -Seconds 3
    }
}
if (-not $ready) {
    Write-Host "Strata antwortet nach $StartTimeoutSec Sekunden nicht. Wird beendet."
    & strata launch --stop
    exit 1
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
