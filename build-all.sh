#!/usr/bin/env bash
# Baut alle drei Programme fuer Linux nacheinander (Manager, Chat, Translate) und packt je ein .deb.
# Ruft die build.sh der Programme auf; Ergebnis: local-ki-<programm>_<Version>_amd64.deb hier im Projektordner
# (ältere Versionen werden dabei gelöscht)
# Die Windows-Fassungen baut build-all.bat (auf Windows).
set -euo pipefail
cd "$(dirname "$0")"

for app in Manager Chat Translate; do
  echo
  echo "===== Local KI $app ====="
  if ! bash "$app/build.sh"; then
    echo
    echo "FEHLER beim Bauen von $app - die weiteren Programme werden nicht mehr gebaut."
    exit 1
  fi
done

echo
echo "Alle drei Programme sind gebaut:"
ls -1 local-ki-*_amd64.deb
