# Prepare and use

This guide covers the automatic GOD-only, 4K-only server in this repository revision.
The published v0.5.0-alpha.1 predates these changes; use its tagged
documentation when running that release. You need a
Raspberry Pi Zero 2 W, a microSD card of at least 8 GB, a data-capable micro-USB
cable, a 2.4 GHz Wi-Fi network, and a host that remains available while using
the console. Use only content you are entitled to use.

The bridge presents read-only storage. It does not sign, modify, or license
games; stock consoles remain subject to their normal content restrictions.
The server and the Pi prove to each other that they hold a shared key, but the
disk data is not encrypted. The web UI password and downloaded Wi-Fi setup
file travel over plain HTTP. Keep both on a trusted LAN; do not expose them to
the internet.

## 1. Prepare the content host

Keep the server running. It connects out to the Pi, so the host needs no
inbound firewall rule for the Pi; see [Connecting Pis](#connecting-pis).

Build the .NET 10 server; see [Building and testing](BUILDING.md). The following
starts a server for inspection and setup. It generates and saves separate Pi
and web UI keys in `server-settings.json` under the cache directory. The web UI
login is printed at every startup; keep it private. The library scan runs in
the background while you prepare the Pi. The server also lists its available
command options at startup; keep console logs private because they contain the
web UI login.

```powershell
dotnet run --project .\server\src\X360NetDrive.Server -- `
  --library-root "D:\Xbox360\Games" `
  --urls "http://192.168.1.50:8081"
```

Alternatively, run a framework-dependent published server from the repository
root, with the .NET 10 ASP.NET Core runtime installed:

```powershell
dotnet .\server\src\X360NetDrive.Server\bin\Release\net10.0\publish\X360NetDrive.Server.dll `
  --library-root "D:\Xbox360\Games" `
  --urls "http://192.168.1.50:8081"
```

Replace the library path and host LAN address. Keep the process running; the
[options](#server-options) are listed below. The
server starts listening at once and indexes the library in the background:
until that finishes `/health` answers HTTP 503 with `"status": "indexing"` and
the ISOs and bytes done so far (and, once images are being read, the rate and an
estimate of the time left), the manifest is not available and no Pi is
connected (unless you used `--serve-while-indexing`, below). A library that cannot be opened stops the server with an error. The
host must have access to the library files.
The server scans recursively for `.iso` files and supported content packages
without following symbolic links or junctions. Unsupported or locked ISOs are
excluded and reported; startup fails if no supported ISO or content package can
be exposed.

The library folder can contain ISOs, existing GOD packages, and standalone
STFS content (including arcade games, add-ons, and title updates). If
`--library-root` is omitted, the current working directory is used.

Open `http://192.168.1.50:8081/health` and the manifest at
`http://192.168.1.50:8081/manifest`. The manifest contains `snapshot`,
`diskBytes`, `sectorBytes` (4096), `games`, `godPackages`, `contentPackages`,
`excluded`, `warnings` and `duplicates`; each entry of `games` names its
`source` and the `packagePath` it is exposed at. The manifest requires the web
UI sign-in (`admin` and the printed web UI password); it is separate from the
key used for server-to-Pi communication.
Check `excluded` and `warnings`. The one disk exposes everything the server
could: a source appears under `excluded` when it is unreadable or unsupported,
or when another source already provides its package path, and under
`duplicates` when it is a further copy of a package that is already exposed.
To serve Pis and enable the library page, use the
[automatic library example](#automatic-god-library) below.

The server answers the Pi's block reads on demand. No padding file is needed. It reads ISO
files without modifying them or creating a full extracted or disk-image copy.
Keep the source files and the running server unchanged while the Xbox has the disk.

Xbox 360 ISO projections use content type `00007000`; original Xbox projections
use `00005000`. Missing title metadata falls back to the filename with a
warning. An ISO without a usable nonzero title ID is excluded. USB visibility
does not establish that an original Xbox title is playable on the console or its
emulator.

### Server options

| Option | Meaning |
| --- | --- |
| `--library-root <directory>` | Folder scanned recursively for ISOs, existing GOD packages and standalone STFS content. Defaults to the current working directory. Give it more than once for a library spread over several folders or disks, for example `--library-root D:\Games --library-root G:\Xbox\Games`: everything found is then named by its folder (`Games/Halo 3/Halo 3.iso`), a folder may not be inside another, and the first scan hashes images on different physical disks at the same time (images on one disk still take turns). |
| `--cache <directory>` | Where hash indexes, ISO metadata, and `server-settings.json` are kept. Defaults to `.cache` under the server's current working directory; restrict access because the settings file contains both keys. On Unix, the settings file is owner-only; on Windows, access relies on the cache directory's ACL. |
| `--urls <address>` | Where the library, health and manifest pages listen, for example `http://192.168.1.50:8081`. Plain `http` only; separate several addresses with `;`. Without it the pages are at `http://localhost:5000`, reachable from the server machine only. |
| `--scan-workers <1-64>` | Maximum concurrent ISO indexing and loose-content inspection operations. Defaults to 8. |
| `--scan-hash-workers <1-16>` | Maximum simultaneous hash-index builds per physical disk. Defaults to 1. |
| `--scan-cached-reads` | On Windows, use the operating system's file cache while hashing instead of unbuffered reads. |
| `--scan-timings` | Log scan-phase and per-ISO timing and I/O details. |
| `--serve-while-indexing` | While a first scan goes on, give the Pis the images indexed so far. Off by default; see [Serving while indexing](#serving-while-indexing). Cannot be used with `--scan-only`. |
| `--scan-only` | Scan and exit without starting the server or connecting Pis. See [Timing a scan](BUILDING.md#timing-a-scan) for diagnostic options. |

See [Connecting Pis](#connecting-pis) for Pi discovery and the setup files.

Options are read from the command line only. Options taking values accept
`--name value` or `--name=value`; switches such as `--scan-only` take no value.
The server does not start with an option it does not know, a missing required
value, or a combination it cannot honour; it prints what is
wrong and exits with code 2. It exits with code 1, also with one line, when the
`--urls` address is already in use or is not one of the machine's, and when
the library cannot be opened. Nothing is read from the library until the
server has its address.

### Serving while indexing

The first scan of a large library reads every ISO once and can take hours on a
USB disk (about 63 MB/s here: roughly 15 hours for 3.5 TB). Later starts take
seconds, because the indexes are saved. By default no Pi is connected until the
first scan has finished. With `--serve-while-indexing` the server instead
connects the Pis as soon as five images are done, and gives each Pi a larger
library from time to time as indexing goes on. The library page says how many
games are available.

Giving a Pi a larger library means hanging up and connecting again, which the
Xbox sees as the USB drive being unplugged and plugged back in. The server does
it only when nothing has read the Pi's drive for a minute and the connection is
at least two minutes old, but the Xbox may still need to rescan the drive, and a
game that is loading when it happens could fail. This has been tested with a
simulated Pi, not on a console: try it while you are watching, and leave the
option off if you would rather wait for the full library.

### Existing GOD packages

Put existing GOD packages under the library folder, which is scanned recursively
without following symbolic links or junctions. Put each package header beside its matching `.data`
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
compared case-insensitively. Inspect `excluded` after startup.

Title extraction supports plaintext and AES-CBC-encrypted XEX resources in
uncompressed, basic-compressed, or normal LZX-compressed images. LZX input is
SHA-1 checked and bounded; see the [server notices](server/THIRD_PARTY_NOTICES.md)
for decoder attribution. Exported executable bytes are not changed.

ISO-derived GOD/SVOD projections are **experimental**, unsigned and unlicensed.
The server scans each image and stores persistent hash metadata in its cache;
`--cache <directory>` changes its location. See
[automatic library](#automatic-god-library) for cost and collision behavior.

Standalone STFS packages found under the library folder are also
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

All of these results were obtained with the earlier data path, in which the Pi
fetched the disk from the server over HTTP. With the current link, in which the
server connects to the Pi, a Pi Zero 2 W attached to a modified Xbox was found
by broadcast and served a one-game and then a 21-game library: the Xbox listed
every title folder on the drive, and GOD data read back through the Xbox
matched the source ISO byte for byte. Bayonetta, a generated GOD package on
that 21-game drive, was then launched from Aurora and ran from the drive.

On that Pi, over 2.4 GHz Wi-Fi, sequential reads reached about 5 MB/s. After
power-on the Pi joined Wi-Fi in about 28 seconds and the drive was attached
about 4 seconds later.

### Automatic GOD library

The server always uses the experimental automatic GOD library and
4096-byte sectors. Everything it can expose is on the drive. Versions with
distinct package paths are all included, even when
they share a title ID. Incomplete and unconfirmed disc sets
are also included with warnings. A package path can hold only one package, so
when two different sources produce the same path one is exposed and the other
is listed under **Excluded sources** with the name of the source that took its
place: a ready-made GOD package wins over loose content, which wins over a GOD
view generated from an ISO, and otherwise the source whose path sorts first
wins. To expose the other one, move or remove the winner and restart the
server. Complete, uniquely numbered native GOD disc sets with matching
version/count and distinct media IDs are grouped; otherwise discs remain
separate and unconfirmed. Xbox dashboards may merge versions that share a title
ID, and coexistence does not prove they will launch.

Start the server; it generates and saves the Pi link key and web UI password.
Save the printed web UI password, then use the authenticated page to download
the Pi setup ZIP as described under [Connecting Pis](#connecting-pis):

```powershell
.\X360NetDrive.Server.exe --library-root "D:\Xbox360\Games" --cache "D:\NetDriveCache" --urls "http://192.168.1.50:8081"
```

Installer discs remain available alongside directly exposed content. Generated
GOD packages for generic expansion installers and explicitly named install discs
use a source-derived title ending in `[Installer]`, with recognized parenthesized
locale tags removed and long names truncated to fit. Existing GOD packages retain their original
metadata. Aurora may retain a cached older title until its catalog is refreshed.
Running an installer may write to Xbox storage and requires a compatible game
version; it does not change the read-only ISO.

The automatic library can include ISOs, existing GOD games,
arcade games and demos. All other imported content, including add-ons and title
updates, is exposed too, whether or not the game it belongs to is in the
library; the page lists it under the game whose title ID it carries. Inspect
the source filenames for GOD and arcade items where a display title is
unavailable. Rescan the USB drive in your dashboard after the library changes;
cached game entries may be stale.

The server also scans an ISO's `Content` tree for supported
STFS add-on packages. Their own title IDs determine which games list them,
even when the installer executable has a different title ID. The page shows
package names and sources; duplicate destinations and
invalid package headers appear in ISO content warnings, with an existing
imported package taking precedence. The original package files are served
read-only from the ISO, without installation or copying. Staged installers,
game edition and region compatibility, content licensing, and recognition on
the virtual USB drive vary and must be tested on the Xbox.
Root-level `title_update*.bin` files and `ExpansionInstaller.ini` are not
imported or executed. The server warns about them and still exposes the
affected installers; a valid update warning includes its title ID, media ID and base
version. These identifiers do not by themselves prove compatibility or that the
Xbox will recognize an update. Updates already installed on the console are
not inspected.

The server's root page lists the exposed games and every Pi the server serves
or has tried to. There is nothing to click: a Pi holding the key is connected
as soon as the library is ready, and reconnected whenever a connection ends.
While the server is stopped or restarting, the Pi takes the drive away from the
Xbox and puts it back when the server returns; after a library change the
dashboard may need to rescan the drive. The page's state for a Pi does not
prove that the Xbox has mounted the drive.

Duplicate handling is deliberately conservative:

- Supported existing GOD/SVOD packages are served unchanged.
- Matching declared content type, execution metadata, full SVOD descriptor,
  part count and size identify a canonical source, even with different filenames.
  An existing GOD is preferred over an equivalent generated projection.
- This is not independent verification of imported payload bytes, signatures or
  licenses. Title ID alone never proves that two packages are duplicates.
- Different releases with distinct paths coexist; when paths collide one source
  is exposed and the other is listed as excluded. Headers and package IDs are
  not rewritten to force coexistence.
- Canonical sources, suppressed duplicates, scan warnings and exclusions are
  visible in the library page and manifests.

The first scan reads every ISO game partition to build SVOD hash tables.
Allow significant startup time and cache storage of roughly 0.49% of partition
bytes (about 15 GiB for 3 TiB). The server keeps two files per ISO in its cache
directory and reuses them on later starts: a checksummed hash index
(`svod-v1-*.hashes`) and a small metadata entry (`iso-v1-*.json`) holding the
IDs, title and icon read from the image. The hash index is matched by a
fingerprint of the image's content together with its size, last-write time and
partition bounds, so moving or renaming the library does not hash it again. The
metadata entry is matched by path, size and last-write time. Keep sources
immutable while serving them; neither match is a full source-content
revalidation.

With a warm cache, startup does not walk each image again (an image that
carries installable content is still read) and checks only the length of each
cached index. A cached index whose length is wrong is discarded and built
again during that start. An index's checksum is verified once, the first time
a console reads that title, so a damaged index shows up as read errors for
that title only. The server discards the damaged file and logs its name;
restart the server to rebuild it.

Unchanged native GOD packages do not need this conversion scan.
Indexing uses a separate sequential-reading handle that reads the next batch of
groups (about 6.5 MiB) while the current one is hashed on all cores; normal game
serving retains random-access reads. New images are hashed one at a time, and
all-zero blocks are not hashed. An HDD already sustaining sequential
throughput may see little or no speedup.

Cache files the current library does not use are removed after 30 days, and
files left by an interrupted scan after one day.

The library must fit one FAT32 disk: at most 16 TiB minus 4096 bytes, with
64 KiB clusters. A library that does not fit stops the server at startup.
Filesystem metadata and allocation reduce usable game capacity; only synthetic
Xbox file reads, not game launches, have been verified above 4 TiB.
The FAT32 individual-file limit remains unchanged; generated SVOD parts fit it.
Original Xbox projections still require
a compatible backwards-compatibility environment; original Xbox gameplay remains
unverified. Stock-console content restrictions are unchanged.

### Connecting Pis

The Pi is passive. It joins the network, listens, and keeps no record of any
server. The server does the rest: it finds the Pis, connects to each, and
serves the library for as long as the connection lasts.

**The keys.** On first start the server generates a random Pi link key and a
separate web UI password, then saves both in `server-settings.json` under the
cache directory. It prints the web UI password at startup; sign in as `admin` with
that password. The Pi link key is never printed. Restrict access to the
settings file. The link key is 32–128 ASCII letters, digits, underscores or
hyphens; each end proves it holds that key before disk data flows. A Pi
without the matching key does not accept a server.

**Prepare the SD card.** On the authenticated server page, enter the Wi-Fi
network name, optional password, and two-letter country code, then download
the setup ZIP. It contains `x360-key.txt` and `x360-netdrive.txt`; extract both
to the Pi card's `bootfs` partition. The archive contains the Pi link key and
Wi-Fi password, so keep it private. To configure multiple Pis, use the same
setup files on each.

For an existing deployment, paste its Pi link key into **Pi connection settings**
on the authenticated server page. Leave the key field blank to keep the current
key. A changed key or address list applies immediately and disconnects connected Pis; changing the
key requires every Pi to hold the replacement key. The server persists it and
uses it for subsequent setup ZIP downloads. The web UI password stays separate.
When upgrading an older server command, remove `--key-file` and `--pi`; enter
the key and any manual Pi addresses on this page instead.

**Finding Pis.** By default the server broadcasts on every local IPv4 network
every few seconds, and each Pi holding the key answers with its address. This
needs the server and the Pi on the same network segment. A Pi found this way
that stops answering is dropped from the page after ten minutes. Where broadcast
cannot reach, or to use only particular Pis, enter comma-separated addresses
in **Pi connection settings**. The server then skips broadcast and connects
only to those addresses; clear the field to restore automatic discovery. A
[fixed address](#3-configure-the-pi) on each Pi keeps them valid. These settings
are saved across restarts and changes immediately reconnect Pis, interrupting
any Xbox using them.

**Ports.** All connections go from the server to the Pi, so the server's
firewall needs nothing opened for the Pi. The Pi listens on TCP port 49833 for
the server's connection and on UDP port 49832 for discovery; its image has no
firewall. The server's own port (`--urls`) is only for the library page and
the health and manifest pages.

**The page.** Open `http://192.168.1.50:8081/` and sign in as `admin` with the
web UI password printed by the server at startup. Use search and the Cards/List controls to navigate the
library, and review the warnings and excluded sources. Under **Pis** the page
lists each Pi with what the server last saw: serving the library, not
reachable, holding a different key, or serving another server's library. A Pi
serves one server at a time; a second server holding the same key is told it
is busy and keeps asking. While the library is still being indexed the page
shows progress; by default no Pi is connected yet.

When a connection ends, for any reason, the Pi detaches the USB drive at once
and the server connects again within seconds. A server or Pi that vanishes
without closing the connection is noticed within about half a minute. Changes
to the host library still require restarting the server.

The Pi link key authenticates the two ends; it does not encrypt or sign disk
data, so someone able to alter traffic could alter what the Xbox reads. The
health page needs no sign-in. HTTP sends the web UI password and downloaded
Wi-Fi setup data in cleartext. Use only a trusted LAN, open the page from the
server machine itself where you can, and do not expose any of this to the
internet.

Nothing here guarantees that the Xbox or dashboard detects or launches every
game.

## 2. Flash the Pi image

Build a public image using [Building and testing](BUILDING.md), or download a
matching [release](https://github.com/gytis-hv/X360-NetDrive/releases) and verify
its SHA-256 using `SHA256SUMS.txt`. The existing v0.5.0-alpha.1 image predates
the current server-to-Pi link and is not a matching image for this revision.
On Linux, with all three archives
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

On the authenticated server page, enter the Wi-Fi network name, optional
password, and actual two-letter country code, then download the setup ZIP.
Extract both files to the Pi card's `bootfs` partition. The generated
`x360-netdrive.txt` uses DHCP by default. Keep the ZIP private: it contains
the Pi link key and possibly your Wi-Fi password.

To assign a fixed address, edit `x360-netdrive.txt` on `bootfs` after
extracting the ZIP and set:

```ini
IP_ADDRESS="192.168.1.60/24"
IP_GATEWAY="192.168.1.1"
IP_DNS=""
```

The server-generated Wi-Fi values are shell-escaped. The file is sourced as
Bash, not parsed as plain INI; when editing values yourself, escape shell
special characters inside double quotes (for example `\$`, `\"`, and `\\`,
and put a backslash before a backtick).

`/24` is the netmask 255.255.255.0 and is assumed when you leave the prefix
out. `IP_DNS` is optional, takes one or more addresses separated by commas,
and defaults to the gateway. Choose an address outside the range your router
hands out, or reserve it there. A fixed address does not depend on a DHCP
server being present, and can be entered in the server's Pi settings. It
needs a WPA2 (or mixed WPA2/WPA3) or open network; a WPA3-only network works
with `dhcp` only. A value the Pi cannot use stops Wi-Fi setup with an error
rather than falling back to another address. After configuring the address,
safely eject the card.

The setup ZIP already contains the matching `x360-key.txt`. Without a valid
key the Pi's agent does not start and no server can connect. See
[Connecting Pis](#connecting-pis).

That is all the Pi is configured with. It stores nothing else and nothing
about the server: it presents a drive while a server is connected and none
otherwise, so the two can be powered on in either order.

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
3. Power on the Xbox. The Pi joins Wi-Fi, the server finds it and connects,
   and the drive appears; how long that takes depends on the network and on
   whether the server has finished indexing. The Xbox assigns the USB drive
   index, which may change after reconnecting.
4. Browse the USB drive using a compatible dashboard/launcher. The manifest's
   `games[].packagePath` for an ISO points to a GOD package header, not a
   directly launchable `default.xex`. The bridge does not override stock-console
   restrictions.

The image uses a read-only root overlay to reduce SD-card write exposure, but
it is not a guarantee against corruption or data loss. Shut down cleanly when
possible, keep backups, and do not disconnect during transfers. Debug snapshots
write to the boot partition and weaken this protection.

## Updating content

Do not change source files while the Xbox is using the drive. Stop using it
first: return to the dashboard, or shut down the Xbox. Update the ISOs or
server options, then restart the server.

Restarting the server disconnects its Pis, which detach the drive; when the
server has finished indexing (or, with `--serve-while-indexing`, has indexed
the first images) it connects to them again and the drive returns with the new
library. Review the warnings and excluded sources on the page,
and rescan the drive in your dashboard if it shows stale entries.

To change the Pi's configuration, power it down, edit `x360-netdrive.txt` or
`x360-key.txt` on the card's `bootfs`, safely eject the card, and
power it back on. Do not power the Pi off while the Xbox is actively reading
the drive.

## Troubleshooting

- **No Wi-Fi:** check 2.4 GHz availability, country code, credentials, and
  Bash escaping. Wi-Fi setup waits for the network to appear in a scan and
  then retries on its own every 15 seconds.
- **No drive:** the Pi presents a drive only while a server is connected to
  it. Open the server's root page and read the line for the Pi under **Pis**.
  If no Pi is listed, the server's broadcast is not reaching it: check that
  the Pi joined Wi-Fi and is on the same network segment, or enter its address
  in **Pi connection settings**. "Holds a different key" means the two keys
  differ. "Could not connect" means the address is wrong or TCP port 49833 is
  blocked between them. If the Pi is being served, check the data cable, Pi
  USB port and Xbox drive index. Inspect `/health`, `excluded`, and `warnings`.
- **No connection after setting a fixed address:** check the address is on
  your router's network and not already in use, and that the gateway is the
  router's address. Correct `x360-netdrive.txt` or set `IP_ADDRESS="dhcp"`.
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
private. It does not copy the settings file. For Wi-Fi and agent errors, use
the debug image's SSH account to inspect the relevant journal:

```bash
sudo journalctl -b --no-pager -u x360-netdrive-wifi.service -u x360-netdrive-agent.service
```

The periodic snapshot holds only the most recent lines of those logs. Do not expose
SSH to the internet.
To stop periodic snapshots temporarily, use
`sudo systemctl disable --now x360-netdrive-diagnostics.timer`; with the root
overlay this lasts until reboot. Rebuild without debug mode to disable it in
the image.
