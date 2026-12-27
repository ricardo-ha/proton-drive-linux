#!/usr/bin/env bash
# Builds the package and installs it for the current user.
set -euo pipefail
cd "$(dirname "$0")/.."
scripts/package.sh "$@"
exec dist/proton-drive-linux-*/install.sh
