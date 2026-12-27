#!/usr/bin/env bash
# Points the Arch package at a published release. Usage: scripts/aur.sh <version>
set -euo pipefail
cd "$(dirname "$0")/../packaging/aur"
VERSION="$1"
SUM="$(curl -fsSL "https://github.com/ricardo-ha/proton-drive-linux/releases/download/v$VERSION/SHA256SUMS" | cut -d' ' -f1)"
[[ "$SUM" =~ ^[0-9a-f]{64}$ ]] || { echo "The release has no valid checksum" >&2; exit 1; }
sed -i -e "s/^pkgver=.*/pkgver=$VERSION/" -e "s/^pkgrel=.*/pkgrel=1/" -e "s/^sha256sums=.*/sha256sums=('$SUM')/" PKGBUILD
makepkg --printsrcinfo > .SRCINFO
