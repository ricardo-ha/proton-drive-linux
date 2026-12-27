#!/usr/bin/env bash
# Downloads Proton's source code at the exact versions this was tested with.
set -euo pipefail
source "$(dirname "$0")/env.sh"
get() { [ -d "$ROOT/vendor/$1" ] || git clone -q "https://github.com/ProtonDriveApps/$1" "$ROOT/vendor/$1"; git -C "$ROOT/vendor/$1" checkout -q "$2"; }
get windows-drive 30f7d686c0e4e76cf079386b8195057c6bd38e7d
get sdk cs/v0.33.1  # the version used by windows-drive
get dotnet-crypto 6a3ed11  # 0.40.x (6 Nov 2026), matching SDK 0.33.1 with the Rust crypto backend
# Changes to Proton's code: case-sensitive names and web sign-in as a third-party client.
git -C "$ROOT/vendor/windows-drive" checkout -q -- . && git -C "$ROOT/vendor/windows-drive" apply "$ROOT/patches/windows-drive.patch"
