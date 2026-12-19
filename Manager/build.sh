#!/usr/bin/env bash
# Baut den Local AI Manager für Linux (eigenständig, mit eingebauter .NET-Laufzeit, amd64) und packt das .deb.
# Braucht einmalig das .NET 10 SDK und Internet (NuGet); dpkg-deb ist auf Ubuntu/Debian immer da.
# Ergebnis: local-ai-manager_<Version>_amd64.deb im Projektordner (ältere Versionen davon werden gelöscht)
# Installieren: sudo apt install ./local-ai-manager_<Version>_amd64.deb
# Die Daten (Config, Tools, Modelle) liegen nicht im Paket, sondern im Datenordner (Standard ~/Local_AI, beim ersten Start wählbar).
set -euo pipefail
# Sprache der Ausgaben: Systemsprache (Deutsch bei de*, sonst Englisch)
case "${LC_ALL:-${LC_MESSAGES:-${LANG:-}}}" in de*) DE=1 ;; *) DE= ;; esac
t() { if [ -n "$DE" ]; then echo "$1"; else echo "$2"; fi; }
cd "$(dirname "$0")/Linux"   # Linux-Fassung; die Windows-Fassung baut build.bat
REPO="$(cd ../.. && pwd)"

export AVALONIA_TELEMETRY_OPTOUT=1   # beim Bauen keine Nutzungsdaten an Avalonia senden

if ! command -v dotnet >/dev/null 2>&1; then
  t "Das .NET 10 SDK fehlt: https://learn.microsoft.com/dotnet/core/install/linux" "The .NET 10 SDK is missing: https://learn.microsoft.com/dotnet/core/install/linux"
  exit 1
fi
if ! command -v dpkg-deb >/dev/null 2>&1; then
  t "dpkg-deb fehlt (Paket dpkg). Gebaut wird auf Ubuntu oder Debian." "dpkg-deb is missing (package dpkg). Building works on Ubuntu or Debian."
  exit 1
fi

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' ../Directory.Build.props | head -n 1)
PACKAGE=local-ai-manager
ROOT=deb/root

t "Baue Local AI Manager $VERSION ..." "Building Local AI Manager $VERSION ..."
rm -rf bin/publish
if ! dotnet publish Local_AI_Manager.Linux.csproj -c Release -r linux-x64 --self-contained true \
    -p:DebugType=none -o bin/publish; then
  echo
  t "FEHLER beim Bauen. Bitte die Meldungen oben an Claude schicken." "ERROR while building. Please send the messages above to Claude."
  exit 1
fi

t "Packe $PACKAGE ..." "Packing $PACKAGE ..."
rm -rf "$ROOT"
mkdir -p "$ROOT/DEBIAN" "$ROOT/opt/$PACKAGE" "$ROOT/usr/bin" \
         "$ROOT/usr/share/applications" "$ROOT/usr/share/icons/hicolor/256x256/apps"
cp -r bin/publish/. "$ROOT/opt/$PACKAGE/"
chmod 755 "$ROOT/opt/$PACKAGE/Local_AI_Manager.Linux"
ln -s "/opt/$PACKAGE/Local_AI_Manager.Linux" "$ROOT/usr/bin/$PACKAGE"
install -m 644 Packaging/local-ai-manager.desktop "$ROOT/usr/share/applications/$PACKAGE.desktop"
install -m 644 Assets/local-ai-manager.png "$ROOT/usr/share/icons/hicolor/256x256/apps/$PACKAGE.png"

# Vorlagen, die der Manager beim Start in den Datenordner kopiert (config.yaml entsteht daraus beim ersten Start)
TEMPLATE="$ROOT/opt/$PACKAGE/template"
install -D -m 644 "$REPO/Config/llama-swap/config.vorlage.linux.yaml" "$TEMPLATE/Config/llama-swap/config.vorlage.linux.yaml"
install -D -m 755 "$REPO/Config/Strata/strata-serve.sh" "$TEMPLATE/Config/Strata/strata-serve.sh"
install -D -m 644 "$REPO/Config/llama-swap/gpu-gate.py" "$TEMPLATE/Config/llama-swap/gpu-gate.py"
install -D -m 644 "$REPO/Config/TabbyAPI/tabby-serve.py" "$TEMPLATE/Config/TabbyAPI/tabby-serve.py"

# Abhängigkeiten der .NET-Laufzeit (ICU je nach Ubuntu-/Debian-Version) und von Avalonia unter X11;
# curl für strata-serve.sh. Empfohlen: git und python3-venv (ComfyUI), ffmpeg (Sticker), notify-send (Meldungen).
# Conflicts/Replaces: entfernt beim Installieren das Paket unter dem alten Namen (local-ki-…, vor der Umbenennung)
cat > "$ROOT/DEBIAN/control" <<CONTROL
Package: $PACKAGE
Conflicts: local-ki-manager
Replaces: local-ki-manager
Version: $VERSION
Architecture: amd64
Section: utils
Priority: optional
Maintainer: Local AI Manager
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libfontconfig1, libx11-6, libice6, libsm6,
 libicu78 | libicu76 | libicu74 | libicu72 | libicu70, curl
Recommends: git, python3, python3-venv, ffmpeg, libnotify-bin
Installed-Size: $(du -sk "$ROOT" | cut -f1)
Description: Lokale KI verwalten (llama-swap, llama.cpp, ComfyUI, Strata)
 Tray-Programm mit Statusfenster: richtet llama-swap, llama.cpp und optional ComfyUI
 und Strata ein, startet und überwacht sie, zeigt Auslastung und lädt Updates.
CONTROL

# Ergebnis direkt in den Projektordner; ältere Pakete dieses Programms (auch im alten Ordner Linux/deb) löschen
rm -f deb/*.deb
rm -f "$REPO/${PACKAGE}"_*_amd64.deb
DEB="$REPO/${PACKAGE}_${VERSION}_amd64.deb"
dpkg-deb --build --root-owner-group "$ROOT" "$DEB"
rm -rf "$ROOT"
rmdir deb 2>/dev/null || true   # alter Ordner, jetzt leer

echo
t "Fertig: $DEB" "Done: $DEB"
t "Installieren: sudo apt install $DEB" "Install: sudo apt install $DEB"
