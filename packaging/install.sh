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
systemctl --user stop drive-linux 2>/dev/null || true
rm -rf "$LIB"
mv "$LIB.new" "$LIB"
ln -sfn "$LIB/drive-linux" "$HOME/.local/bin/drive-linux"
cp "$HERE/drive-linux.service" "$HOME/.config/systemd/user/drive-linux.service"
systemctl --user daemon-reload
systemctl --user enable --now drive-linux
echo "Installed. Sign in with: drive-linux login"
