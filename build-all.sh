#!/usr/bin/env bash
# Baut alle drei Programme fuer Linux nacheinander (Manager, Chat, Translate) und packt je ein .deb.
# Ruft die build.sh der Programme auf; Ergebnis: local-ai-<programm>_<Version>_amd64.deb hier im Projektordner
# (ältere Versionen werden dabei gelöscht)
# Die Windows-Fassungen baut build-all.bat (auf Windows).
set -euo pipefail
cd "$(dirname "$0")"

for app in Manager Chat Translate; do
  echo
  echo "===== Local AI $app ====="
  if ! bash "$app/build.sh"; then
    echo
    echo "FEHLER beim Bauen von $app - die weiteren Programme werden nicht mehr gebaut."
    exit 1
  fi
done

# versions.json für das Release (der Manager liest daraus, ob es neue Versionen gibt; mit den Paketen hochladen)
ver() { sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$1/Directory.Build.props" | head -n1; }
printf '{"manager":"%s","chat":"%s","translate":"%s"}\n' "$(ver Manager)" "$(ver Chat)" "$(ver Translate)" > versions.json

echo
echo "Alle drei Programme sind gebaut:"
ls -1 local-ai-*_amd64.deb
echo "versions.json: $(cat versions.json)"
