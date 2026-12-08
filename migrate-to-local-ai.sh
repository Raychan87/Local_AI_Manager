#!/usr/bin/env bash
# Einmaliger Umzug nach der Umbenennung "Local KI" -> "Local AI" (Linux). Ohne sudo.
#   ~/.config/Local_KI_Manager, Local_KI_Chat, Local_KI_Translate, LokalKI, ~/.local/share/Local_KI_Chat,
#   Local_KI_Translate und ~/.cache/Local_KI_Chat  ->  ~/.config/Local_AI/Manager, Chat, Translate, Config
#   (kopieren, danach alte Ordner löschen); Datenordner ~/LocalKI -> ~/Local_AI (nur der Standardordner);
#   Autostart und "Mit Local AI übersetzen" im Dateimanager umstellen.
# Danach die neuen Pakete installieren (sudo apt install ./local-ai-*.deb) – die alten local-ki-* entfernt apt dabei.
set -uo pipefail

CFG="${XDG_CONFIG_HOME:-$HOME/.config}"
DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
CACHE="${XDG_CACHE_HOME:-$HOME/.cache}"
NEW="$CFG/Local_AI"
OLD_ROOT="$HOME/LocalKI"
NEW_ROOT="$HOME/Local_AI"
FAILED=0

echo "===== Umzug Local KI -> Local AI ====="
echo

# ---- 1. Laufende Programme (sonst sind Dateien in Benutzung, llama-swap arbeitet im alten Ordner)
running=$(command -v pgrep >/dev/null && pgrep -fa "Local_(KI|AI)_(Manager|Chat|Translate)\.Linux|llama-swap|llama-server" | grep -v "migrate-to-local-ai" || true)
if [ -n "$running" ]; then
  echo "Laeuft noch:"
  echo "$running" | sed 's/^/  /'
  echo
  echo "Bitte Manager, Chat und Translate beenden (Tray -> Beenden; llama-swap und llama-server enden mit dem Manager)"
  echo "und das Skript erneut starten."
  exit 1
fi

# ---- Ordner $1 nach $2 kopieren, danach $1 löschen (bei Fehler bleibt $1)
move_folder() {
  local src="$1" dst="$2"
  if [ ! -d "$src" ]; then echo "  $src – nicht vorhanden"; return; fi
  mkdir -p "$dst"
  if cp -a "$src/." "$dst/"; then
    rm -rf "${src:?}"
    echo "  $src -> $dst"
  else
    echo "  FEHLER beim Kopieren von $src – der alte Ordner bleibt"
    FAILED=1
  fi
}

# ---- 2. Einstellungen und Daten der Programme
echo "Ordner:"
move_folder "$CFG/Local_KI_Manager" "$NEW/Manager"
move_folder "$CFG/Local_KI_Chat" "$NEW/Chat"
move_folder "$DATA/Local_KI_Chat" "$NEW/Chat"
move_folder "$CACHE/Local_KI_Chat" "$NEW/Chat"
move_folder "$CFG/Local_KI_Translate" "$NEW/Translate"
move_folder "$DATA/Local_KI_Translate" "$NEW/Translate"
move_folder "$CFG/LokalKI" "$NEW/Config"

# ---- 3. Datenordner ~/LocalKI -> ~/Local_AI (nur der Standardordner; ein selbst gewählter Ordner bleibt)
echo
echo "Datenordner:"
SETTINGS="$NEW/Manager/settings.json"
current=""
[ -f "$SETTINGS" ] && current=$(sed -n 's/.*"dataFolder"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$SETTINGS" | head -n 1)
if [ -n "$current" ] && [ "${current%/}" != "$OLD_ROOT" ]; then
  echo "  eigener Ordner $current – bleibt"
elif [ ! -d "$OLD_ROOT" ]; then
  echo "  $OLD_ROOT – nicht vorhanden"
elif [ -e "$NEW_ROOT" ]; then
  echo "  $NEW_ROOT gibt es schon – $OLD_ROOT bleibt (bitte selbst zusammenführen)"
  FAILED=1
else
  mv "$OLD_ROOT" "$NEW_ROOT" && echo "  $OLD_ROOT -> $NEW_ROOT"
  if [ -f "$SETTINGS" ]; then
    sed -i "s#\"dataFolder\"\([[:space:]]*:[[:space:]]*\)\"$OLD_ROOT/\?\"#\"dataFolder\"\1\"$NEW_ROOT\"#" "$SETTINGS"
    echo "  settings.json: dataFolder = $NEW_ROOT"
  fi
  # Python-Umgebungen (venv) tragen ihren Pfad in Startskripten und pyvenv.cfg
  fixed=0
  while IFS= read -r -d '' f; do
    if grep -qI "$OLD_ROOT" "$f" 2>/dev/null; then
      sed -i "s#$OLD_ROOT/#$NEW_ROOT/#g; s#$OLD_ROOT\$#$NEW_ROOT#g" "$f" && fixed=$((fixed + 1))
    fi
  done < <(find "$NEW_ROOT/Tools" \( -path '*/bin/*' -o -name pyvenv.cfg -o -name '*.pth' \) -type f -size -1024k -print0 2>/dev/null)
  [ "$fixed" -gt 0 ] && echo "  $fixed Dateien in Tools/ auf den neuen Pfad gesetzt (venv)"
fi
ROOT="$NEW_ROOT"; [ -n "$current" ] && [ "${current%/}" != "$OLD_ROOT" ] && ROOT="$current"

# config.yaml: alter Pfad (falls eingetragen) und Markierungen "# --- vom Local KI Manager ..." – sonst findet der
# Manager seine Abschnitte nicht. Sicherung wie beim Manager in Data/Backup/config.
CONF="$ROOT/Config/llama-swap/config.yaml"
if [ -f "$CONF" ] && grep -qE "Local KI |$OLD_ROOT/" "$CONF"; then
  mkdir -p "$ROOT/Data/Backup/config"
  cp "$CONF" "$ROOT/Data/Backup/config/config.yaml.bak-migrate-$(date +%Y%m%d-%H%M%S)" \
    && sed -i "s#$OLD_ROOT/#$NEW_ROOT/#g; s/Local KI /Local AI /g" "$CONF" \
    && echo "  config.yaml angepasst (Sicherung in Data/Backup/config)"
fi
if [ -f "$ROOT/Tools/llama.cpp/local-ki-variante.txt" ]; then
  mv "$ROOT/Tools/llama.cpp/local-ki-variante.txt" "$ROOT/Tools/llama.cpp/local-ai-variante.txt"
  echo "  Tools/llama.cpp/local-ai-variante.txt umbenannt"
fi

# ---- 4. Autostart und Dateimanager-Eintrag
echo
echo "Einträge:"
convert_entry() {
  local old="$1" new="$2"
  [ -f "$old" ] || return
  sed 's/local-ki-/local-ai-/g; s/Local KI/Local AI/g; s/Local_KI_/Local_AI_/g' "$old" > "$new" && rm -f "$old"
  echo "  $(basename "$old") -> $(basename "$new")"
}
convert_entry "$CFG/autostart/local-ki-manager.desktop" "$CFG/autostart/local-ai-manager.desktop"
convert_entry "$DATA/applications/local-ki-translate-background.desktop" "$DATA/applications/local-ai-translate-background.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$DATA/applications" 2>/dev/null

# ---- 5. Hinweise
echo
left=$(find "$CFG" "$DATA" -maxdepth 3 -path "$NEW" -prune -o -type f -size -1024k -print0 2>/dev/null \
       | xargs -0 -r grep -lI "$OLD_ROOT" 2>/dev/null | head -n 20)
if [ -n "$left" ] && [ ! -d "$OLD_ROOT" ]; then
  echo "Diese Dateien enthalten noch den alten Pfad $OLD_ROOT (z. B. Strata-Presets) – bitte prüfen:"
  echo "$left" | sed 's/^/  /'
  echo
fi
if dpkg -l 'local-ki-*' 2>/dev/null | grep -q '^ii'; then
  echo "Alte Pakete sind noch installiert. Neue Pakete installieren (die alten werden dabei entfernt):"
  echo "  sudo apt install ./local-ai-manager_*.deb ./local-ai-chat_*.deb ./local-ai-translate_*.deb"
  echo
fi
if [ "$FAILED" -ne 0 ]; then echo "Fertig, aber nicht alles hat geklappt – siehe Meldungen oben."; else echo "Fertig."; fi
