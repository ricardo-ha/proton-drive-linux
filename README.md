# Drive Linux

**Unofficial** Proton Drive client for Linux. It uses Proton's sync engine
([windows-drive](https://github.com/ProtonDriveApps/windows-drive), GPL-3.0) and SDK, with its own Linux layer.
Not affiliated with or supported by Proton. License: GPL-3.0.

## Install
Requires x86_64, glibc 2.39 or later, systemd and `secret-tool` (libsecret) with an unlocked keyring.
Download the package from Releases, then:

    sha256sum -c SHA256SUMS
    tar xf drive-linux-*-linux-x64.tar.gz
    drive-linux-*-linux-x64/install.sh

It installs for your user only and starts on login. Run the installer of a newer release to update.

## Usage
    drive-linux login            # opens the browser; the app never sees your password
    drive-linux add ~/folder     # shows up in Proton Drive > Computers
    drive-linux status
    journalctl --user -u drive-linux -f

## Building
Requires Rust, git and curl, plus a local .NET 10 SDK in `.dotnet/sdk`:

    curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0 --install-dir .dotnet/sdk --no-path
    scripts/fetch-vendor.sh && scripts/build-vendor.sh && scripts/install.sh
    ./dn test src/DriveLinux.Tests -c Release

## Releasing
Pushing a `vX.Y.Z` tag builds, tests and publishes the package with GitHub Actions.

## Layout
- `src/DriveLinux.Fs`: files, trash and inotify.
- `src/DriveLinux.Daemon`: service and commands.
- `packaging/`: installer and systemd unit.
- `patches/`: changes to Proton's code.
- `vendor/`: Proton's code at pinned versions (not stored in git).

## Data safety
- Downloads are written separately and take their place atomically; if you edited the file meanwhile, your version is kept.
- Every local deletion goes to the system trash.
- The session is stored encrypted, with the key in the system keyring.
- No telemetry or error reports are sent to Proton.

## Current limitations
- Syncs the folders you choose, with a full copy on disk. No cloud-only files and no "My files" yet.
- `drive-linux remove` moves the cloud copy of the folder to the Proton trash. Local files stay.
- The computer is listed as Windows on the web, because the engine has no Linux type.
- Symbolic links, nested mounts and permissions are not synced.
- Proton will change its encryption model (expected late 2026 or early 2027): `vendor/` will need updating.
