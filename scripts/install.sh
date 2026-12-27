#!/usr/bin/env bash
# Installs for the current user, without sudo. To start it on login: systemctl --user enable drive-linux
set -euo pipefail
source "$(dirname "$0")/env.sh"
OUT="$ROOT/dist"
rm -rf "$OUT"
dotnet publish "$ROOT/src/DriveLinux.Daemon" -c Release -o "$OUT" -v quiet -clp:NoSummary -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false
"$OUT/drive-linux" check-services
systemctl --user stop drive-linux 2>/dev/null || true
mkdir -p ~/.local/lib ~/.local/bin ~/.config/systemd/user
rm -rf ~/.local/lib/drive-linux
cp -r "$OUT" ~/.local/lib/drive-linux
ln -sfn ~/.local/lib/drive-linux/drive-linux ~/.local/bin/drive-linux
cat > ~/.config/systemd/user/drive-linux.service <<'U'
[Unit]
Description=Drive Linux (unofficial Proton Drive sync)
After=graphical-session.target
StartLimitIntervalSec=300
StartLimitBurst=5

[Service]
ExecStart=%h/.local/lib/drive-linux/drive-linux daemon
Restart=on-failure
RestartSec=15
TimeoutStopSec=30
NoNewPrivileges=true

[Install]
WantedBy=default.target
U
systemctl --user daemon-reload
systemctl --user start drive-linux
