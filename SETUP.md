# Prepare and use

This guide covers the automatic GOD-only, 4K-only server in this repository revision.
The published v0.5.0-alpha.1 predates these changes; use its tagged
documentation when running that release. You need a
Raspberry Pi Zero 2 W, a microSD card of at least 8 GB, a data-capable micro-USB
cable, a 2.4 GHz Wi-Fi network, and a host that remains available while using
the console. Use only content you are entitled to use.

The bridge presents read-only storage. It does not sign, modify, or license
games; stock consoles remain subject to their normal content restrictions.
The disk and catalog endpoints have no authentication. Restrict access to a
trusted LAN and firewall; do not expose them to the internet.

## 1. Prepare the content host

Configure the host firewall to allow the Pi to reach the server, and keep
the server running. Generic WebDAV folders are not supported.

Build the .NET 10 server; see [Building and testing](BUILDING.md). The following
starts a server for inspection without enabling its control page:

```powershell
dotnet run --project .\server\src\X360NetDrive.Server -- `
  --iso-root "D:\Xbox360\ISOs" `
  --urls "http://192.168.1.50:8081"
```

Alternatively, run a framework-dependent published server from the repository
root, with the .NET 10 ASP.NET Core runtime installed:

```powershell
dotnet .\server\src\X360NetDrive.Server\bin\Release\net10.0\publish\X360NetDrive.Server.dll `
  --iso-root "D:\Xbox360\ISOs" `
  --urls "http://192.168.1.50:8081"
```

Replace the ISO path and host LAN address. Keep the process running. The host
must have access to the ISO files and the Pi must be able to reach the port.
The server scans recursively for `.iso` files, ignores other files and does
not follow symbolic links or junctions. Unsupported or locked ISOs are
excluded and reported; startup fails if no supported ISO or content package can
be exposed.

For one ISO, use `--iso "D:\Xbox360\Game.iso"` instead of `--iso-root`.
`--iso` can also name a directory containing exactly one immediate ISO.
Use only one of `--iso` and `--iso-root`; an optional `--title "My Game"`
overrides the title in single-ISO mode.

For a mixed library, use `--library-root "D:\Xbox360\Games"` instead of
`--iso`, `--iso-root`, or `--god-root`. It scans the same directory for ISOs,
existing GOD packages, and standalone STFS content (including arcade games,
add-ons, and title updates).

Open `http://192.168.1.50:8081/health` and the root URL
`http://192.168.1.50:8081/`. The root response contains `games`, `godPackages`, `contentPackages`, `excluded`,
`warnings`, `sectorBytes` (4096), and a `disk` path such as
`/exports/<snapshot>/disk`. Check `excluded` and
`warnings` before connecting the Pi. `/catalog` lists games; the initial disk
represents automatic defaults, not necessarily every conflicting version.
To enable the control page and connect a Pi, use the
[automatic library example](#automatic-god-library) below.

The server exposes its disks using HTTP byte ranges. No padding file is needed. It reads ISO
files without modifying them or creating a full extracted or disk-image copy.
Keep the source files and the running server unchanged while the Xbox has the disk.

Xbox 360 ISO projections use content type `00007000`; original Xbox projections
use `00005000`. Missing title metadata falls back to the filename with a
warning. An ISO without a usable nonzero title ID is excluded. No extracted
`Games/ISOs/` or `Games/Original/` folders are exported. USB visibility does
not establish that an original Xbox title is playable on the console or its
emulator.

### Existing GOD packages

Add `--god-root "D:\Xbox360\GOD"` to an `--iso` or `--iso-root` command, or
use it alone. The directory is scanned recursively without following symbolic
links or junctions. Put each package header beside its matching `.data`
directory, for example:

```text
GOD/
  downloaded/game/<package-name>
  downloaded/game/<package-name>.data/Data0000
  downloaded/game/<package-name>.data/Data0001
```

The server reads the title ID and content type from the header and exposes the
original files as `Content/0000000000000000/<TitleID>/<ContentType>/<package-name>`
and its adjacent `.data` directory. It supports SVOD packages with content type
`00007000` or `00005000`. Package headers, consecutive data-part names, count,
and total size are checked, but digital signatures, hashes, licenses, and launchability
are not verified. Incomplete, invalid, inaccessible, or duplicate packages are
excluded and reported in the startup log and manifest; duplicate paths are
compared case-insensitively. Inspect `excluded` before connecting the Pi.

Title extraction supports plaintext and AES-CBC-encrypted XEX resources in
uncompressed, basic-compressed, or normal LZX-compressed images. LZX input is
SHA-1 checked and bounded; see the [server notices](server/THIRD_PARTY_NOTICES.md)
for decoder attribution. Exported executable bytes are not changed.

ISO-derived GOD/SVOD projections are **experimental**, unsigned and unlicensed.
The server scans each image and stores persistent hash metadata in its cache;
`--cache <directory>` changes its location. See
[automatic library](#automatic-god-library) for cost and collision behavior.

Standalone STFS packages found under `--god-root` or `--library-root` are also
exposed unchanged under the native title ID and content type folders. Their
header fields are checked, but package hashes, signatures and licenses are not
validated. Arcade games, add-ons and title updates may require console or
launcher configuration and suitable licenses; visibility does not prove they
will launch. The library must fit one volume; check `excluded` and startup logs.

Generated headers include the conventional unrestricted license descriptor,
but remain unsigned: this does not create a Microsoft signature or entitlement.
Neither GOD generation nor 4K geometry establishes launch compatibility.
Original Xbox titles also require a compatible backwards-compatibility environment.
No Xbox patches are installed by these options; unmodified-console game
restrictions remain unchanged.

On the current modified test console, Juiced 2: HIN gameplay was user-confirmed
with generated GOD on both sector sizes. This was a small disk with package
data below 2 TiB. An Xbox debug file read subsequently verified GOD data above
2 TiB and synthetic files at 4, 8, 12 and 15.998 TiB. The near-16 TiB probe
scanned approximately 2 GiB of FAT metadata over Wi-Fi before becoming available,
taking several minutes. A Rambo gameplay session was reported, but its source
was not independently confirmed. Original Xbox GOD gameplay and game launches
above 4 TiB remain unverified; longer loading times were reported.

### Automatic GOD library

The server always uses the experimental automatic GOD library and
4096-byte sectors. Versions with distinct package paths are automatically
included even when they share a title ID. Incomplete and unconfirmed disc sets
are also included with warnings. The control page allows a choice between
versions whose paths collide; no colliding version is chosen automatically.
Complete, uniquely numbered native GOD disc sets with matching version/count
and distinct media IDs are grouped; otherwise discs remain separate and
unconfirmed. Xbox dashboards may merge versions that share a title ID, and
coexistence does not prove they will launch.

Use the same control token setup described below:

```powershell
.\X360NetDrive.Server.exe --library-root "D:\Xbox360\Games" --cache "D:\NetDriveCache" --urls "http://192.168.1.50:8081" --public-url "http://192.168.1.50:8081" --control-token-file "D:\private\x360-token.txt"
```

Remove `--god`, `--god-only`, `--selection-only`, `--iso-metadata-layout`,
`--auto-library`, and `--sector-bytes` from older server commands: these
removed options cause startup to fail explicitly, including when set to their
former defaults. The only geometry is 4096-byte sectors. Existing selections from the old
manual mode may be stale or conflict; review and apply the library again.
Non-conflicting games are now included automatically and cannot be individually
disabled on the page. A library that previously fit as a manual selection may
exceed the single-disk capacity and prevent startup; reduce the configured
library while the Xbox is not using it, then restart.

In `/control`, non-conflicting versions say **Automatically included**.
Installer discs remain available alongside directly exposed content. Generated
GOD packages for generic expansion installers and explicitly named install discs
use a source-derived title ending in `[Installer]`, with recognized parenthesized
locale tags removed and long names truncated to fit. Existing GOD packages retain their original
metadata. Aurora may retain a cached older title until its catalog is refreshed.
Running an installer may write to Xbox storage and requires a compatible game
version; it does not change the read-only ISO.
Choose between conflicting versions, confirm the Xbox is idle, then **Apply active versions**.
An empty list of explicit choices means "use automatic defaults", not "disconnect".
The **Active** and **With conflicts** filters describe configured choices, not
proof that the Xbox has mounted them. No option change submits the form.
Stale saved choices are reported for review. Restarting/scanning the server
does not itself reconnect USB; apply the choices before using a new snapshot.
The current page has no disconnect button in this mode. To physically disconnect,
stop using the drive and shut down the Xbox before unplugging the Pi's USB cable.
The saved selection is retained and can be recreated when the Pi starts again
and the server is available.

Duplicate handling is deliberately conservative:

- Supported existing GOD/SVOD packages are served unchanged.
- Matching declared content type, execution metadata, full SVOD descriptor,
  part count and size identify a canonical source, even with different filenames.
  An existing GOD is preferred over an equivalent generated projection.
- This is not independent verification of imported payload bytes, signatures or
  licenses. Title ID alone never proves that two packages are duplicates.
- Different releases with distinct paths coexist; paths that collide require a
  choice. Headers and package IDs are not rewritten to force coexistence.
- Canonical sources, suppressed duplicates, scan warnings and exclusions are
  visible in the control page and manifests.

The first scan reads every ISO game partition to build SVOD hash tables.
Allow significant startup time and cache storage of roughly 0.49% of partition
bytes (about 15 GiB for 3 TiB). The server retains checksummed hash indexes
across restarts and reuses them without rereading the entire payload when source
path, size, last-write time and partition bounds match. Keep sources immutable
while serving them; this fingerprint is not a full source-content revalidation.
Even with a warm cache, startup reopens ISO metadata and reads the full cached
indexes to verify their checksums. Large libraries can therefore still take
significant time to become ready.
Unchanged native GOD packages do not need this conversion scan.
Indexing uses a separate sequential-reading handle with one group of read-ahead;
normal game serving retains random-access reads. This overlaps reads with hashing
but does not avoid the initial full-partition scan or change the hash-cache format.
An HDD already sustaining sequential throughput may see little or no speedup.

A corrupt cache is explicitly reported, with the path to rebuild; recursive
scans exclude that source instead of exporting invalid hash metadata. Stop the
server before removing only the named invalid cache and restarting. Old persistent
caches are not garbage-collected automatically.

The automatic default library and each chosen version set must fit one FAT32
disk: at most 16 TiB minus 4096 bytes, with 64 KiB clusters.
Filesystem metadata and allocation reduce usable game capacity; only synthetic
Xbox file reads, not game launches, have been verified above 4 TiB.
The FAT32 individual-file limit remains unchanged; generated SVOD parts fit it.
Update both server and Pi software together: the Pi rejects older 512-byte
server manifests rather than reinterpreting them. Do not switch a
live drive while the Xbox is using it. Original Xbox projections still require
a compatible backwards-compatibility environment; original Xbox gameplay remains
unverified. Stock-console content restrictions are unchanged.

### Server-controlled selection

The server hosts the selection page; the Pi runs an agent rather than a web
page. Configure the same unique random
token (32–128 ASCII letters, digits, underscores or hyphens) in the Pi bootfs
`x360-admin-token.txt` and in a private file on the server. Use a securely generated token, for example
`openssl rand -hex 32`, and restrict access to both files.

Start the server using the [automatic library example](#automatic-god-library)
with a host address reachable by the Pi. Open `http://192.168.1.50:8081/control`
and sign in as `admin` with the token. Use search and the Cards/List controls
to navigate the library. Filtering does not change hidden choices. Review
conflicts, confirm the Xbox is idle, and click **Apply active versions**.
The page's status does not prove that the Xbox has mounted the drive.

The server discovers a matching agent using authenticated IPv4 broadcast on
UDP port 49832 and connects to its TCP control port (8080 by default). Allow
both through local firewalls. Discovery requires the same broadcast network;
if unavailable or more than one agent shares the token, add
`--pi-url "http://<Pi-IP>:8080"` to choose the Pi explicitly.
The server does not reconnect USB merely because it discovers the Pi.

The automatic library can include ISOs, existing GOD games,
arcade games and demos. Other imported content with matching nonzero title IDs,
including add-ons and title updates, is included automatically; a missing or
incorrect title ID prevents matching. Inspect the source filenames for GOD
and arcade items where a display title is unavailable. Rescan the USB drive in
your dashboard after switching selections; cached game entries may be stale.

The server also scans an ISO's `Content` tree for supported
STFS add-on packages. Their own title IDs determine which games list and
automatically include them, even when the installer executable has a different
title ID. The page shows package names and sources; duplicate destinations and
invalid package headers appear in ISO content warnings, with an existing
imported package taking precedence. The original package files are served
read-only from the ISO, without installation or copying. Staged installers,
game edition and region compatibility, content licensing, and recognition on
the virtual USB drive vary and must be tested on the Xbox.
Root-level `title_update*.bin` files and `ExpansionInstaller.ini` are not
imported or executed. The server warns about them and keeps affected installers
selectable; a valid update warning includes its title ID, media ID and base
version. These identifiers do not by themselves prove compatibility or that the
Xbox will recognize an update. Updates already installed on the console are
not inspected.

Oversized or invalid selections are rejected before the current USB is
disconnected. Returning to the dashboard and confirming the drive is idle is
required before applying a selection. The server saves the last accepted
selection in its cache (`--selection-state` overrides its path); the Pi also
stores it for source reconnects. Changes to the host library still require
restarting the server and reconnecting the Pi. If a previously selected game
disappears, update the choices before reconnecting. The page has no separate
disconnect button; an empty choice list applies automatic defaults.

The shared token protects the control endpoints, not the disk, catalog or
selection APIs. HTTP sends the token in cleartext, including on the local
network; use only a trusted LAN or configure HTTPS for both control connections.
The Pi agent does not terminate TLS itself; an HTTPS reverse proxy is required
for an HTTPS `--pi-url`.
Do not expose these services to the internet. A lost connection or failed
operation can leave USB detached; check the status and Pi system logs. The
Pi needs the server to be available when reconnecting.

Selection snapshots remain readable until the server stops. The server accepts
up to 128 distinct selections per run; once reached, stop using the drive and
restart the server before making further selections. Like the existing disk
endpoint, the catalog and selection API are unauthenticated and must remain on
a trusted LAN. This mode does not guarantee that the Xbox or dashboard detects
or launches every game.

## 2. Flash the Pi image

Build a public image using [Building and testing](BUILDING.md), or download a
[release](https://github.com/gytis-hv/X360-NetDrive/releases/tag/v0.5.0-alpha.1)
and verify its SHA-256 using `SHA256SUMS.txt`. On Linux, with all three archives
and `SHA256SUMS.txt` in the same directory, run `sha256sum --check SHA256SUMS.txt`.
On Windows, run `Get-FileHash .\x360-netdrive-rpi-zero2w.img.xz -Algorithm SHA256`
in PowerShell and compare its hash with the image entry in `SHA256SUMS.txt`;
repeat for each downloaded server archive. Checksums detect corruption but do
not authenticate downloads if an attacker can replace both files. Obtain them
from the official release page over HTTPS. Decompress `.img.xz`
to `.img` if your imager does not support `.xz`. Public images have no
interactive login or SSH; a separate private debug build can enable them.
Never publish debug images containing your account or distribute credentials.

Flash the `.img` using Raspberry Pi Imager or balenaEtcher. Disable Raspberry
Pi Imager's OS customization: the image is already configured. Flashing erases
the selected card, so verify the target first. Reinsert the card and open its
`bootfs` partition.

## 3. Configure the Pi

Edit `x360-netdrive.txt` on `bootfs`:

```ini
WIFI_SSID="Your_2.4GHz_Network"
WIFI_PASSWORD="Your_WiFi_Password"
WIFI_COUNTRY="US"
```

Use your actual country code. The file is sourced as Bash, not parsed as plain INI:
edit only trusted files, and escape shell-special characters in quoted values
(for example `\$`, `\"`, and `\\` inside double quotes; put a backslash before
any backtick). Do not share the configured file: it contains your Wi-Fi password.

Put the same shared token used by the server into `x360-admin-token.txt` on
`bootfs`, then safely eject the card. The Pi agent listens on TCP port 8080 and
answers discovery on UDP port 49832; it serves no web page. Without a valid
token it cannot accept control requests. See
[server-controlled selection](#server-controlled-selection).

The Pi stores its last selection in `x360-netdrive/selection.json` on bootfs
and recreates it when the source starts. An unmounted or fresh Pi exports no
USB drive. Older profile files, card-configured server URLs and multi-volume
exports are no longer used: configure the token and mount a fresh selection
from the server. No existing files are automatically migrated or deleted.

With 4K sectors, the USB disk reports 4 TiB minus 4096 bytes
(4,398,046,507,008 bytes) when its source fits; larger sources report 16 TiB
minus 4096 bytes (17,592,186,040,320 bytes). Near-16 TiB synthetic file reads
were verified on a modified Xbox, but game launches at that size remain unverified
and FAT scanning can take several minutes. Sources are padded with zeroes without
expanding their filesystem; oversized or unaligned sources are rejected.
Each FAT32 file remains limited to 4,294,967,295 bytes.

## 4. Connect and use

1. Insert the card in the Pi. Connect its inner **USB data** port (not `PWR IN`)
   to an Xbox USB port with a data-capable cable.
2. Do **not** simultaneously connect a separate power supply to `PWR IN`:
   this can cause power backfeed.
3. Power on the Xbox. Wait for Wi-Fi and the bridge; availability depends on
   network and host startup. The Xbox assigns the USB drive index, which may
   change after reconnecting.
4. Browse the USB drive using a compatible dashboard/launcher. The manifest's
   `games[].launchPath` for an ISO points to a GOD package header, not a
   directly launchable `default.xex`. The bridge does not override stock-console
   restrictions.

The image uses a read-only root overlay to reduce SD-card write exposure, but
it is not a guarantee against corruption or data loss. Shut down cleanly when
possible, keep backups, and do not disconnect during transfers. Debug snapshots
write to the boot partition and weaken this protection.

## Updating content

Do not change source files or the virtual layout while the Xbox is using it.
Stop using the disk and disconnect it first: shut down the Xbox and unplug the
Pi as described above. Update the ISOs or server options, then restart the server.

If the Pi was unplugged, reconnect it before using the control page; it will
attempt to recreate its saved selection when it starts. Wait for the server to
finish indexing, review missing games or conflicts, and, once the Xbox is idle,
apply the desired selection on the control page. Old card-configured server
URLs are not used by the current Pi agent.

The simplest way to change the Pi configuration is to power it down after
disconnecting, edit `x360-netdrive.txt` on the card's `bootfs`, safely eject
the card, and power it back on. Avoid restarting the bridge while the Xbox is
actively reading it.

## Troubleshooting

- **No Wi-Fi:** check 2.4 GHz availability, country code, credentials, and
  Bash escaping. Wi-Fi setup retries independently of the USB bridge.
- **No drive:** a fresh Pi has no mounted selection. Check that the server has
  finished indexing, the shared token matches, and a selection was applied.
  Check `/control` for agent and service errors, and confirm the server's
  `--public-url` is reachable from the Pi. Check the data cable, Pi USB port,
  Xbox drive index and local firewall; use `--pi-url` if discovery fails.
  Inspect `/health`, `excluded`, and `warnings`.
- **Missing or incorrectly named ISO:** inspect the server's manifest and logs;
  locked or unsupported images are excluded, and title fallback is reported.
- **Game does not start:** USB enumeration is not proof of game compatibility.
  Check console/content restrictions and the launcher configuration. GOD/SVOD
  projection remains experimental.

For deeper diagnosis, build the private `HEADLESS_DEBUG=1` image described in
[Building and testing](BUILDING.md). It enables SSH and writes
`bootfs/x360-debug.log` about every minute after startup, capped at 128 KiB.
Find the Pi's IP in your router or on HDMI and use the account created during
the build. The log can contain SSIDs and local network details; treat it as
private. It does not copy the settings file. For agent and source errors, use
the debug image's SSH account to inspect the relevant journal:

```bash
sudo journalctl -b --no-pager -u x360-netdrive-control.service -u x360-netdrive-source.service -u x360-netdrive.service
```

The periodic snapshot does not include every agent or source log. Do not expose
SSH to the internet.
To stop periodic snapshots temporarily, use
`sudo systemctl disable --now x360-netdrive-diagnostics.timer`; with the root
overlay this lasts until reboot. Rebuild without debug mode to disable it in
the image.
