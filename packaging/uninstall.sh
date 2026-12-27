#!/usr/bin/env bash
# Removes the installation made by install.sh. Your files, session and synced folders are kept,
# so that you can install again, or switch to the package of your distribution, and continue.
set -euo pipefail
UNITS="$HOME/.config/systemd/user"
for unit in proton-drive-linux-tray proton-drive-linux; do
  if [ -e "$UNITS/$unit.service" ]; then
    systemctl --user disable --now "$unit"
    rm "$UNITS/$unit.service"
  fi
done
systemctl --user daemon-reload
rm -rf "$HOME/.local/lib/proton-drive-linux"
rm -f "$HOME/.local/bin/proton-drive-linux" "$HOME/.local/share/applications/proton-drive-linux.desktop" \
  "$HOME/.local/share/icons/hicolor/scalable/apps/proton-drive-linux.svg"
echo "Removed. Your settings are still in ${XDG_DATA_HOME:-$HOME/.local/share}/proton-drive-linux"
