ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"  # bash only; from other shells, use ./dn
export DOTNET_ROOT="$ROOT/.dotnet/sdk" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export PATH="$DOTNET_ROOT:$PATH"
