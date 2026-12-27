#!/usr/bin/env bash
# Builds the release package. Usage: scripts/package.sh [version]
set -euo pipefail
source "$(dirname "$0")/env.sh"
VERSION="${1:-0.4.0}"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Invalid version: $VERSION" >&2; exit 1; }
NAME="proton-drive-linux-$VERSION-linux-x64"
OUT="$ROOT/dist/$NAME"
rm -rf "$ROOT/dist"
mkdir -p "$OUT/licenses"
dotnet publish "$ROOT/src/ProtonDriveLinux.Daemon" -c Release -o "$OUT/app" -v quiet -clp:NoSummary \
  -p:Version="$VERSION" -p:DebugType=none -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false
( cd "$ROOT" && cargo build --release --locked )
cp "$ROOT/target/release/proton-drive-linux-tray" "$ROOT/target/release/proton-drive-linux-gui" "$OUT/app/"
"$ROOT/scripts/rust-licenses.sh" "$OUT/licenses/rust"
cp "$ROOT/gui/ui/icons/logo.svg" "$OUT/proton-drive-linux.svg"
cp "$ROOT/packaging/proton-drive-linux.desktop" "$ROOT/packaging/install.sh" "$ROOT/packaging/uninstall.sh" "$ROOT"/packaging/*.service "$ROOT/README.md" "$ROOT/LICENSE.md" "$OUT/"
cp "$ROOT/vendor/windows-drive/LICENSE-MIT.md" "$OUT/licenses/windows-drive-MIT.md"
cp "$ROOT/vendor/sdk/LICENSE.md" "$OUT/licenses/proton-sdk-MIT.md"
cp "$ROOT/vendor/dotnet-crypto/LICENSE.txt" "$OUT/licenses/proton-dotnet-crypto-MIT.txt"
PROTON_DRIVE_LINUX_DATA="$(mktemp -d)" "$OUT/app/proton-drive-linux" check-services
tar -C "$ROOT/dist" --owner=0 --group=0 -czf "$ROOT/dist/$NAME.tar.gz" "$NAME"
( cd "$ROOT/dist" && sha256sum "$NAME.tar.gz" > SHA256SUMS && cat SHA256SUMS )
