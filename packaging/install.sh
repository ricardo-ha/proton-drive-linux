#!/usr/bin/env bash
# Installs or updates Proton Drive Linux for the current user, without sudo.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LIB="$HOME/.local/lib/proton-drive-linux"

command -v secret-tool >/dev/null || { echo "secret-tool is required (package libsecret on Arch and Fedora, libsecret-tools on Debian and Ubuntu)." >&2; exit 1; }
# In a folder of its own: it must not touch, or create, the real one.
CHECK="$(mktemp -d)"
trap 'rm -rf "$CHECK"' EXIT
PROTON_DRIVE_LINUX_DATA="$CHECK" "$HERE/app/proton-drive-linux" check-services

UNITS="$HOME/.config/systemd/user"
DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
APPS="$HOME/.local/share/applications"
ICONS="$HOME/.local/share/icons/hicolor/scalable/apps"
# Updates respect what the user chose about starting on login.
FIRST_TIME=yes
if [ -e "$UNITS/proton-drive-linux.service" ]; then FIRST_TIME=no; fi

mkdir -p "$HOME/.local/lib" "$HOME/.local/bin" "$HOME/.config/systemd/user"
rm -rf "$LIB.new"
cp -r "$HERE/app" "$LIB.new"
# One at a time: systemctl stops nothing if any of the units does not exist yet.
for unit in proton-drive-linux-tray proton-drive-linux drive-linux-tray drive-linux; do
  if systemctl --user --quiet is-active "$unit"; then systemctl --user stop "$unit"; fi
done

# Versions before 0.3.0 were called drive-linux: keep their session and folders, and remove the rest.
if [ -d "$DATA/drive-linux" ] && [ ! -e "$DATA/proton-drive-linux/Mappings.json" ]; then
  rm -rf "$DATA/proton-drive-linux"
  mv "$DATA/drive-linux" "$DATA/proton-drive-linux"
fi
for unit in drive-linux-tray drive-linux; do
  if [ -e "$UNITS/$unit.service" ]; then systemctl --user disable "$unit"; rm "$UNITS/$unit.service"; fi
done
rm -rf "$HOME/.local/lib/drive-linux"
rm -f "$HOME/.local/bin/drive-linux" "$APPS/drive-linux.desktop" "$ICONS/drive-linux.svg"

rm -rf "$LIB"
mv "$LIB.new" "$LIB"
ln -sfn "$LIB/proton-drive-linux" "$HOME/.local/bin/proton-drive-linux"
cp "$HERE"/*.service "$HOME/.config/systemd/user/"
mkdir -p "$APPS" "$ICONS"
cp "$HERE/proton-drive-linux.svg" "$ICONS/proton-drive-linux.svg"
sed "s|@LIB@|$LIB|" "$HERE/proton-drive-linux.desktop" > "$APPS/proton-drive-linux.desktop"
systemctl --user daemon-reload
if [ "$FIRST_TIME" = yes ]; then systemctl --user enable proton-drive-linux proton-drive-linux-tray; fi
systemctl --user start proton-drive-linux
if systemctl --user --quiet is-active graphical-session.target && systemctl --user --quiet is-enabled proton-drive-linux-tray; then systemctl --user start proton-drive-linux-tray; fi
echo "Installed. Open Proton Drive Linux from your applications menu."
