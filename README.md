# Proton Drive Linux

**Unofficial** Proton Drive client for Linux, with a window, a status icon and a command line.
It is a third-party application, not affiliated with or supported by Proton.

The sync logic is not a reimplementation: it is the engine of Proton's own open-source
[Windows app](https://github.com/ProtonDriveApps/windows-drive), compiled for Linux with a few small patches,
together with Proton's [SDK](https://github.com/ProtonDriveApps/sdk) and
[cryptography library](https://github.com/ProtonDriveApps/dotnet-crypto). This project adds what Windows provided:
file access, change detection, the trash, the keyring, and its own interface.

> [!WARNING]
> This is a young project. It has been tested with real data, but by very few people: keep another copy of anything important.

## Install
Requires x86_64, glibc 2.39 or later, systemd and `secret-tool` (libsecret) with an unlocked keyring.
Download the package from Releases, then:

    sha256sum -c SHA256SUMS
    tar xf proton-drive-linux-*-linux-x64.tar.gz
    proton-drive-linux-*-linux-x64/install.sh

It installs for your user only and starts on login. Run the installer of a newer release to update, or `uninstall.sh` to
remove it. Neither touches your files.

### Arch Linux
It is not in the AUR yet. Meanwhile, this downloads the release and installs it with `pacman`:

    git clone https://github.com/ricardo-ha/proton-drive-linux.git
    cd proton-drive-linux/packaging/aur
    makepkg -si

## Usage
Open **Proton Drive Linux** from your applications menu, or use the command line:

    proton-drive-linux login            # opens the browser; the app never sees your password
    proton-drive-linux my-files on      # full copy of "My files" in ~/ProtonDrive, synced both ways
    proton-drive-linux add ~/folder     # any other folder; shows up in Proton Drive > Computers
    proton-drive-linux status
    proton-drive-linux deletions        # when many deletions are on hold
    journalctl --user -u proton-drive-linux -f

## Updates
Once a day it asks GitHub whether there is a newer version, and tells you. It never installs anything by itself, and the
request carries nothing about you. To turn it off, use Settings or `proton-drive-linux updates off`.
If Proton stops accepting the version you have, it says so clearly instead of just not syncing.

## Status icon
It appears in any bar or desktop that shows StatusNotifierItem icons: KDE Plasma, Waybar, and others.
GNOME needs the AppIndicator extension. Waybar needs its `tray` module:

    "modules-right": ["tray", "clock"]

Syncing does not depend on the icon. To disable it: `systemctl --user disable --now proton-drive-linux-tray`

## Building
Requires Rust, git and curl, plus a local .NET 10 SDK in `.dotnet/sdk`:

    curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0 --install-dir .dotnet/sdk --no-path
    scripts/fetch-vendor.sh && scripts/build-vendor.sh && scripts/install.sh
    ./dn test src/ProtonDriveLinux.Tests -c Release
    cargo test

## Releasing
Pushing a `vX.Y.Z` tag builds, tests and publishes the package with GitHub Actions.

## Layout
- `src/ProtonDriveLinux.Fs`: files, trash and inotify.
- `src/ProtonDriveLinux.Daemon`: service and commands.
- `gui/` and `tray/`: window and status icon, in Rust. `client/` is what they share.
- `packaging/`: installer and systemd unit.
- `patches/`: changes to Proton's code.
- `vendor/`: Proton's code at pinned versions (not stored in git).

## Data safety
- Downloads are written separately and take their place atomically; if you edited the file meanwhile, your version is kept.
- Files deleted in the cloud go to the system trash, never straight to nothing.
- If more than 50 items are deleted locally within 10 minutes, the rest are not sent to the cloud until you accept them.
- The session is stored encrypted, with the key in the system keyring.
- No telemetry or error reports are sent to Proton.

## Current limitations
- Everything synced has a full copy on disk. There are no cloud-only files.
- Files shared with you, photos and folders of other computers are not synced.
- `proton-drive-linux remove` moves the cloud copy of the folder to the Proton trash. Local files stay.
- The computer is listed as Windows on the web, because the engine has no Linux type.
- Symbolic links, nested mounts and permissions are not synced.
- Proton will change its encryption model (expected late 2026 or early 2027): `vendor/` will need updating.

## License
GPL-3.0, like the Windows app whose engine it uses. See `LICENSE.md`.
Proton and Proton Drive are trademarks of Proton AG, used here only to say what this program works with.
