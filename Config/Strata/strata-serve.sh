#!/bin/sh
# strata-serve.sh – Linux-Gegenstück zu strata-serve.ps1
# Zwischenstück für llama-swap: startet Strata im Hintergrund und bleibt offen,
# solange der Server antwortet. llama-swap beendet Strata über cmdStop (strata launch --stop).
#
# Aufruf (wie unter Windows, damit der Manager die Presets in config.yaml erkennt):
#   sh Config/Strata/strata-serve.sh -Port ${PORT} -Preset "Name" [-Context 64k] [-Set none] [-Kv int8] [-Drafting dflash2]
#   -Context  Kontext (z. B. 64k, 128k oder Token-Zahl); "preset" = so wie im Strata-Preset gespeichert
#   -Set      Zusatzeinstellungen für strata launch (--set), kommagetrennt; "none" = keine (nur das Preset)
#   -Kv       Speicherformat des Kontexts (--kv), z. B. int8; leer = Vorgabe des Presets
#   -Drafting Drafting fest vorgeben (z. B. dflash2); leer = Strata entscheidet

Port=8081
Preset="Q4"
Context="128k"
Set="conversation-cache-mib=2048,resident-budget-gib=38"
Kv=""
Drafting=""
# Normales Zeitlimit für den ganzen Start (strata launch + bis der Server antwortet). Bei Engine-Update, Tuning oder
# Download gilt es nicht (dann begrenzt nur healthCheckTimeout von llama-swap, 2 Stunden).
StartTimeoutSec=900

while [ $# -gt 0 ]; do
    case "$1" in
        -Port) Port="$2"; shift 2 ;;
        -Preset) Preset="$2"; shift 2 ;;
        -Context) Context="$2"; shift 2 ;;
        -Set) Set="$2"; shift 2 ;;
        -Kv) Kv="$2"; shift 2 ;;
        -Drafting) Drafting="$2"; shift 2 ;;
        -StartTimeoutSec) StartTimeoutSec="$2"; shift 2 ;;
        *) echo "Unbekannter Parameter: $1"; shift ;;
    esac
done

# Protokoll je Preset in Local_AI/Data/Logs (Skript liegt in Local_AI/Config/Strata), wird fortgeschrieben
logs="$(cd "$(dirname "$0")/../.." && pwd)/Data/Logs"
mkdir -p "$logs"
log="$logs/strata-serve-$Preset.log"
exec >>"$log" 2>&1

zeit() { date +%H:%M:%S; }
echo "$(zeit) ===== Start: Port $Port, Preset $Preset, Kontext $Context"
# /health antwortet ohne API-Key (neuere Strata-Versionen verlangen ihn für /v1/models und melden sonst 401)
url="http://127.0.0.1:$Port/health"

# Programme des Benutzers (Strata installiert sich nach ~/.local/bin)
case ":$PATH:" in *":$HOME/.local/bin:"*) ;; *) PATH="$HOME/.local/bin:$PATH" ;; esac

# Antwortet der Server? (curl, sonst wget) – am System-Proxy vorbei, der lokale Adressen sonst mit 503 beantwortet
antwortet() {
    if command -v curl >/dev/null 2>&1; then
        curl -fsS --noproxy '*' --max-time "$1" "$url" >/dev/null 2>&1
    else
        wget -q --no-proxy -T "$1" -O /dev/null "$url" >/dev/null 2>&1
    fi
}

# Strata starten (--no-tui kehrt sofort zurück, der Server läuft weiter).
# --restart ersetzt einen Strata-Server, der noch mit anderen Einstellungen läuft.
set -- launch --preset "$Preset" --port "$Port"
if [ -n "$Context" ] && [ "$Context" != "preset" ]; then set -- "$@" --context "$Context"; fi
if [ -n "$Set" ] && [ "$Set" != "none" ]; then
    old_ifs=$IFS; IFS=','
    for s in $Set; do
        s=$(echo "$s" | sed 's/^ *//; s/ *$//')
        [ -n "$s" ] && set -- "$@" --set "$s"
    done
    IFS=$old_ifs
fi
if [ -n "$Kv" ]; then set -- "$@" --kv "$Kv"; fi
if [ -n "$Drafting" ]; then set -- "$@" --drafting "$Drafting"; fi
set -- "$@" --no-tui --restart
echo "strata $*"
beginn=$(date +%s)
# ab dieser Zeile im Protokoll die Ausgabe dieses Starts
ab=$(( $(wc -l < "$log") + 1 ))
# Lange Schritte von strata launch: dann kein eigenes Zeitlimit (Engine-Update, Tuning, Modell- oder Draft-Download)
lang=0
lang_pruefen() {
    if [ $lang -eq 0 ] && sed -n "$ab,\$p" "$log" | sed 's/^[[:space:]]*//' \
        | grep -q -E '^(Downloading the engine|Unpacking |Test-starting the engine|Tuning for the best speed|Measuring your current settings|Trying|Getting .* ready|Updating the draft layer|MTP draft layer|fetching|Preparing the draft layer)'; then
        lang=1
        echo "$(zeit) Langer Schritt (Update/Tuning/Download): eigenes Zeitlimit aus."
    fi
}
zu_lange() { [ $lang -eq 0 ] && [ $(( $(date +%s) - beginn )) -gt "$StartTimeoutSec" ]; }
beenden() {
    echo "$(zeit) $1 Wird beendet."
    strata launch --stop
    exit 1
}

# strata launch im Hintergrund (Ausgabe landet im Protokoll), dabei das Zeitlimit prüfen
strata "$@" &
pid=$!
while kill -0 "$pid" 2>/dev/null; do
    lang_pruefen
    if zu_lange; then
        kill "$pid" 2>/dev/null
        beenden "Strata ist nach $StartTimeoutSec Sekunden nicht gestartet."
    fi
    sleep 1
done
wait "$pid"
code=$?
lang_pruefen
if [ $code -ne 0 ]; then
    echo "$(zeit) Strata konnte nicht gestartet werden (Exitcode $code)."
    exit $code
fi

# Warten, bis das Modell geladen ist (dauert 1-3 Minuten); dasselbe Zeitlimit ab Beginn, außer nach einem langen Schritt
until antwortet 5; do
    if zu_lange; then beenden "Strata antwortet nach $StartTimeoutSec Sekunden nicht."; fi
    sleep 3
done
echo "$(zeit) Strata läuft auf Port $Port."

# Offen bleiben, solange Strata antwortet. Fällt der Server aus, endet das Skript,
# damit llama-swap merkt, dass Strata nicht mehr läuft.
fehler=0
while true; do
    sleep 10
    if antwortet 10; then
        fehler=0
    else
        fehler=$((fehler + 1))
        echo "$(zeit) Strata antwortet nicht ($fehler/3)"
        if [ $fehler -ge 3 ]; then
            echo "$(zeit) Strata antwortet nicht mehr - Skript endet, llama-swap sieht das Modell als beendet."
            exit 1
        fi
    fi
done
