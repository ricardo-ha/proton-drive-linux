#!/usr/bin/env bash
# Builds the Proton dependencies that are not on NuGet and puts them in ./nuget
set -euo pipefail
source "$(dirname "$0")/env.sh"
C="$ROOT/vendor/dotnet-crypto"
( cd "$C/src/rust/proton-crypto-ffi" && cargo build --release )
mkdir -p "$C/bin/runtimes/linux-x64/native"
cp "$C/src/rust/proton-crypto-ffi/target/release/libproton_crypto.so" "$C/bin/runtimes/linux-x64/native/"
# _ProtonUseLockFile=false: Proton's lock file pins the hash of its internal crypto package; here we use one built from its source.
pack() { dotnet pack "$1" -c Release -o "$ROOT/nuget" -p:RestoreConfigFile="$ROOT/nuget.config" -p:TreatWarningsAsErrors=false -p:EnforceCodeStyleInBuild=false -p:RunAnalyzers=false -p:Version="$2" -p:CryptoBackend=rust -p:_ProtonUseLockFile=false -v quiet; }
pack "$C/src/dotnet/Proton.Cryptography.csproj" 0.40.1
S="$ROOT/vendor/sdk/client/cs/src"
pack "$S/Proton.Sdk/Proton.Sdk.csproj" 0.33.1-rust
pack "$S/Proton.Drive.Sdk/Proton.Drive.Sdk.csproj" 0.33.1-rust
ls -la "$ROOT/nuget"
