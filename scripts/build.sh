#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "$0")/env.sh"
dotnet build "$ROOT/src/ProtonDriveLinux.Daemon" -c Release -v quiet -clp:NoSummary -p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -p:NoWarn=Photos%3BNU1903 "$@"
