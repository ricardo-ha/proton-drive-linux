#!/usr/bin/env bash
# Copies the license files of the crates linked into the tray program. Usage: scripts/rust-licenses.sh <folder>
set -euo pipefail
cd "$(dirname "$0")/../tray"
OUT="$1"
cargo metadata --locked --format-version 1 --filter-platform x86_64-unknown-linux-gnu |
  jq -r '.packages[] | select(.source != null) | [.name, .version, .license // "unknown", .manifest_path] | @tsv' |
  while IFS=$'\t' read -r name version license manifest; do
    mkdir -p "$OUT/$name-$version"
    echo "$license" > "$OUT/$name-$version/SPDX"
    find "$(dirname "$manifest")" -maxdepth 1 -type f \( -iname 'licen[sc]e*' -o -iname 'copying*' -o -iname 'unlicense*' -o -iname 'notice*' \) -exec cp {} "$OUT/$name-$version/" \;
  done
