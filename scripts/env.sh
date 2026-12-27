ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"  # bash only; from other shells, use ./dn
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# Prefer the local SDK; otherwise use the one on the PATH.
if [ -x "$ROOT/.dotnet/sdk/dotnet" ]; then
  export DOTNET_ROOT="$ROOT/.dotnet/sdk" PATH="$ROOT/.dotnet/sdk:$PATH"
fi
