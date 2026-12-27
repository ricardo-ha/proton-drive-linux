#!/usr/bin/env bash
# Installs or updates Drive Linux for the current user, without sudo.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LIB="$HOME/.local/lib/drive-linux"

command -v secret-tool >/dev/null || { echo "secret-tool is required (package libsecret on Arch and Fedora, libsecret-tools on Debian and Ubuntu)." >&2; exit 1; }
"$HERE/app/drive-linux" check-services

mkdir -p "$HOME/.local/lib" "$HOME/.local/bin" "$HOME/.config/systemd/user"
rm -rf "$LIB.new"
cp -r "$HERE/app" "$LIB.new"
# One at a time: systemctl stops nothing if any of the units does not exist yet.
for unit in drive-linux-tray drive-linux; do
  if systemctl --user --quiet is-active "$unit"; then systemctl --user stop "$unit"; fi
done
rm -rf "$LIB"
mv "$LIB.new" "$LIB"
ln -sfn "$LIB/drive-linux" "$HOME/.local/bin/drive-linux"
cp "$HERE"/*.service "$HOME/.config/systemd/user/"
systemctl --user daemon-reload
systemctl --user enable --now drive-linux
systemctl --user enable drive-linux-tray
if systemctl --user --quiet is-active graphical-session.target; then systemctl --user start drive-linux-tray; fi
echo "Installed. Sign in from the status icon or with: drive-linux login"
