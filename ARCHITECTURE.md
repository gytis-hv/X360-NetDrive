# X360-NetDrive architecture

This document describes the implementation in the current repository revision,
not every published image. The [functional requirements](FRD.md) include
product targets as well as current behavior. Build and operating
instructions are in [BUILDING.md](BUILDING.md) and
[SETUP.md](SETUP.md).

## System overview

```text
  X360 Net Server                              Raspberry Pi Zero 2 W
  ---------------                              ---------------------
  finds Pis (UDP broadcast or UI addresses) ->  answers, proving it holds the key
  connects (TCP)                      ------>  listens; never connects out
  key handshake, both ways           <------>  key handshake, both ways
  answers block reads                <------   kernel block device /dev/nbd0
                                                        |
                                                        v
  Xbox 360  <-------- USB mass-storage gadget  <--------+
```

The server generates the FAT disk and serves its blocks over a connection it
opens to each Pi. The Pi is passive: it holds Wi-Fi settings and a key, keeps
no state, and presents a drive only while a server is connected. Generic
WebDAV sources are not supported.

The Pi presents one read-only, removable USB mass-storage interface with one
LUN. The Xbox assigns its visible drive name and may change it on reconnect.
USB visibility does not prove that a launcher can run every title.

## Host server

The required .NET server, **X360 Net Server**, indexes a library
of ISOs and projects them as GOD packages backed by the original
files. Indexing runs in the background: the server takes its address first
(and stops if it cannot), then answers
`/health` with progress, refuses the manifest with HTTP 503 and connects to no
Pi until the library is open. With `--serve-while-indexing` the Pis are given
what is indexed so far instead (see below). A library that cannot be opened stops the
server. It builds a virtual file tree rather than making a complete extracted
copy. Xbox 360 projections use content type `00007000`; original Xbox XDVDFS
images use `00005000`. The server
reports exclusions and warnings and assigns a library snapshot identifier.
Changes to the library require a server restart, which reconnects its Pis.
Detecting or generating a package does not establish launchability.

The library folder is also scanned for existing GOD header and `.data`
pairs. The server validates SVOD metadata, consecutive parts, declared count
and total size, and merges their unchanged file-backed nodes into
`Content/0000000000000000/<TitleID>/<ContentType>/`. It reports malformed
or duplicate packages; it does not verify digital signatures, hashes or licenses.
Header and part identities participate in the snapshot.
The same scan imports standalone STFS content, including arcade games, add-ons
and title updates, into their native content type directories. `--library-root`
uses one source directory for both ISO and content scans. Package presence does
not prove licensing or launch compatibility. The library must fit one FAT32
disk; each file is limited to 4,294,967,295 bytes. A library that does not fit
fails at startup.
If no source is specified, the server uses its current working directory for
both recursive ISO discovery and content import.

There is no selection: the one disk exposes every source that was scanned, and
every imported content package whatever title it belongs to. Two things are
left out, and both are reported. A further copy of a package that is already
exposed is a **duplicate**. A source whose package path another source already
provides is **excluded**, because a path can hold one package: a ready-made GOD
package wins over loose content, which wins over a GOD view generated from an
ISO, and within a kind the source whose path sorts first wins. Declared GOD
execution metadata, the SVOD descriptor, part count and size determine duplicate
identity; canonicalization prefers existing GOD packages. It does not hash-verify
imported payloads or equate matching title IDs. Confirmed ISO disc-set metadata
is retained when a native GOD is canonical; complete unique native disc-number,
version/count and media-ID sets are grouped for display. Incomplete and
unconfirmed sets are exposed with warnings. Xbox dashboards may merge versions
sharing a title ID.

The cache directory holds two things per ISO. A **hash index** with a SHA-256
integrity footer is published through a unique staging file and a final rename.
It is keyed by a fingerprint of the image's content (its volume descriptor and
sampled blocks) together with its size and timestamp, not by its path, so
moving or renaming a library does not hash it again. A **metadata entry**, keyed by
path, size and timestamp, records the IDs, title and icon read from the image,
so a restart does not walk every image's directory tree and decompress its
executable. An image that carries installable content (a `Content` folder, a
title update, an installer configuration) has what a scan makes of it saved
too: the downloadable-content packages to expose, with where each lies in the
image and its display data, and the warnings to report. That is worked out
while the image is first indexed, together with the images indexed beside it,
and an entry that holds it is kept under another name. Using the entry reads
nothing from the image, so a restart does not open the packages again; whether
a package fits beside the others, or its path is already taken, is decided
afresh each time, in image order, so warnings come out the same either way. A
read that failed on the disk is never saved. A library whose root is also the
GOD root does not reopen the ISOs it has just indexed to look for loose content
packages.

Loose-content probes are cached per source root, including files that are not
STFS packages. An unchanged path, size and timestamp reuse the saved header and
display metadata; each source is still opened so inaccessible files are reported.
Changed or damaged entries are probed again, and failed reads are not cached.
Cached STFS headers are validated against the source before reuse; invalid
metadata is reported as a cache miss, not a source exclusion. Overlapping scans
in one server process serialize cache publication and merge their probe updates,
so an older scan does not discard unrelated updates saved by another scan.
This also avoids repeating header reads for unselected ISOs in later interim
scans without assuming that every `.iso` is actually an ISO. As with ISO metadata,
changing a file while preserving both its size and timestamp can leave its cached
description stale.

A hash index is built by reading the whole image once, front to back. On Windows
that pass opens the file without the operating system's buffering and reads it
in aligned 8 MiB steps, which a disk serves as fast as cached sequential reads,
so the terabytes of a library are not pushed through the file cache and out of
the memory the rest of the machine is using. A volume that refuses unbuffered
reads is read the ordinary way, as is every file on other platforms. The
sequential reader is opened only after the build gate is acquired and the cache
is checked again; reusing an index does not allocate its scan buffer. Images on
the same physical disk are hashed one at a time (`--scan-hash-workers`
changes that), images on different disks at the same time.

Metadata entries are keyed by path, so moving a library to another drive or
folder would miss all of them, and describing the images again takes minutes on
a spinning disk (twenty-odd seeks each). Each entry therefore also has an
*alias*: a small file named by the image's file name, the name of its folder,
its size and its timestamp, which says which entry describes it. An image that
misses its entry by path is looked up by alias; if the entry's check agrees (a
digest of the image's XDVDFS volume descriptor, which carries the time the
volume was made, and of its root directory: two reads) the entry is used and
copied to the image's new path. Anything else is read as before: a renamed
image or folder, a changed timestamp, an entry saved before entries carried the
check, an alias that names anything but a cache entry. A flat library whose
root folder is renamed is not recognised, because the folder is part of the key;
the usual one-folder-per-title layout is.

Cache reuse verifies the index, not the source payload; source files must
remain immutable while exported. Initial indexing reads all ISO game partitions
and needs roughly 0.49% additional storage. Each restart opens several ISOs at
a time and checks only the length of each cached index; a cache whose length is
wrong is discarded and built again. The SHA-256 footer is verified once,
when a client first reads that title's hash tables, so a restart does not read
the caches of games nobody opens. A cache that fails that check is deleted and
reads of its title fail until the server is restarted, which builds it again.
New images are hashed one at a
time on each physical disk, since a scan is already bound by that disk's
bandwidth, and an image on another disk is hashed meanwhile; all-zero
blocks are not hashed. The disk is found from the path: the device number of a
drive letter's volume on Windows, the mount and the block device behind it in
`/proc/self/mountinfo` and sysfs on Linux, and where that cannot be told (a
network share, a volume spanning disks) the volume or share itself, which only
costs overlap. A library may be given as several roots; what each holds is
named by a label (its folder's name) so that two disks with the same folder
layout stay apart. Cache files the current library does not use are removed
after 30 days, and files left by an interrupted scan after one day.

**Serving while indexing.** A first scan of a large library reads every image
once, which takes hours on a USB disk. With `--serve-while-indexing` the library
host does not make the Pis wait for it. Images can finish out of order, so the
host keeps the length of the unbroken run of finished
ones. Every 30 seconds it checks whether at least five more (or 2% of all) are
done since the last publication, and no more than every ten minutes it opens a
library of that run from the caches, which is quick because the images are
cached by then, and publishes it. The final library, once it is open, is
published last. A Pi is always given the newest library, and holds a lease on
it: a replaced library is closed when its last lease is released, never while a
Pi is reading it.

A Pi serving an older library is given the newer by hanging up and connecting
again, which the Xbox sees as the drive being unplugged and plugged back in. So
it is only done once the Pi's drive has not been read for a minute (the console
is at the dashboard, not loading a game) and the connection is at least two
minutes old. The Xbox may need to rescan the drive afterwards. This path is
tested against a fake Pi; how a console reacts to the drive going away and
coming back has not been checked on hardware, which is why the option is off by
default. Without it the server behaves as before: no Pi is connected until the
whole library is open.

Imported GOD parts and loose content files are closed once they have been
validated and reopened on first read, so a large library does not hold
thousands of file handles. A file whose size or timestamp changed in between is
refused rather than served.

The server exposes:

| Endpoint | Current purpose |
| --- | --- |
| `/health` | `ready` with counts, or HTTP 503 `indexing` with the ISOs and bytes done so far, the rate at which images without a saved index are being read, and an estimate of the time left (`null` until known). |
| `/` | Web-key-authenticated library page listing the games and Pis, with a Wi-Fi provisioning form. |
| `/setup/pi` | POST-only, web-key-authenticated download of Pi setup files containing the Pi link key and submitted Wi-Fi settings. |
| `/manifest` | JSON manifest: the snapshot, the disk length and geometry, and the exposed games, exclusions, duplicates and warnings. Requires the same web UI sign-in as the library page. |

The disk itself is not served over HTTP. It reaches a Pi only over the
authenticated connection described under [Pi link](#pi-link).

The snapshot is a hash of the sources and the layout: it is the same after a
restart with an unchanged library and different when the library changes.

The disk is generated on demand from the same virtual tree: the server
constructs partition and FAT metadata and maps data extents to virtual files.
The manifest declares `sectorBytes: 4096`, with an experimental
16 TiB-minus-one-sector ceiling and 64 KiB clusters; there is no other
geometry to choose.
Filesystem overhead reduces usable capacity. Synthetic files were read on a
modified Xbox at up to 15.998 TiB; game launches above 4 TiB remain unverified.
Capacity planning, disk metadata and manifest geometry agree; the geometry
participates in the snapshot identity. See [automatic-library setup](SETUP.md#automatic-god-library).
Its FAT volume ID is derived from the snapshot; this ID is not proven to be
the Aurora device ID. Experimental GOD/SVOD projection and its cache do not
establish launcher compatibility.

Implementation: [Program.cs](server/src/X360NetDrive.Server/Program.cs),
[GameLibrary.cs](server/src/X360NetDrive.Server/Library/GameLibrary.cs),
[ExistingGodPackage.cs](server/src/X360NetDrive.Server/God/ExistingGodPackage.cs),
and [Fat32Disk.cs](server/src/X360NetDrive.Server/Fat/Fat32Disk.cs).

### Server code map

Data flows one way: sources are scanned into **library items**, an **export
plan** drops duplicates and path conflicts, the remaining items are
**projected** into one FAT32 volume, and the **catalog** describes the exposed
games for the library page. Each step has one home:

| Concept | Meaning | Code |
| --- | --- | --- |
| Library item | One exposed source: an ISO, a ready-made GOD package, or a loose content package. Carries the package paths it contributes. | [LibraryItem.cs](server/src/X360NetDrive.Server/Library/LibraryItem.cs) |
| Package location | `Content/0000000000000000/{title}/{type}/{name}`, parsed once. Decides game versus add-on. | `PackageLocation` in [LibraryItem.cs](server/src/X360NetDrive.Server/Library/LibraryItem.cs) |
| Scan | Reads ISOs, a GOD root, and content embedded in ISOs. One reader per source kind, sharing a `ScanContext`. | [LibraryScanner.cs](server/src/X360NetDrive.Server/Library/LibraryScanner.cs), [IsoImageIndexer.cs](server/src/X360NetDrive.Server/Library/IsoImageIndexer.cs), [GodRootImporter.cs](server/src/X360NetDrive.Server/Library/GodRootImporter.cs), [EmbeddedContentScanner.cs](server/src/X360NetDrive.Server/Library/EmbeddedContentScanner.cs) |
| Catalog and versions | The exposed games; duplicate GOD sources collapse to one canonical entry; multi-disc sets group into versions for display. | [CatalogBuilder.cs](server/src/X360NetDrive.Server/Library/CatalogBuilder.cs), [GameGrouping.cs](server/src/X360NetDrive.Server/Library/GameGrouping.cs) |
| Export plan | Everything is exposed except duplicates and sources whose package path is already taken; decides which source wins a path. | [ExportPlan.cs](server/src/X360NetDrive.Server/Library/ExportPlan.cs), [VolumeProjection.cs](server/src/X360NetDrive.Server/Library/VolumeProjection.cs) |
| Library | The aggregate that owns the opened sources and exposes the catalog and the one disk. | [GameLibrary.cs](server/src/X360NetDrive.Server/Library/GameLibrary.cs) |
| Library host | Opens the library in the background and reports progress until it is ready; with `--serve-while-indexing` also publishes libraries of the images done so far and lends the newest to each Pi. | [LibraryHost.cs](server/src/X360NetDrive.Server/Library/LibraryHost.cs) |
| Caches | ISO metadata entries, and cleanup of cache files no library uses. | [IsoMetadataCache.cs](server/src/X360NetDrive.Server/Library/IsoMetadataCache.cs), [CacheJanitor.cs](server/src/X360NetDrive.Server/Library/CacheJanitor.cs) |
| Pi link service | Finds Pis, connects to each, and keeps every one supplied until the server stops; holds the state the page shows. | [PiLinkService.cs](server/src/X360NetDrive.Server/Pis/PiLinkService.cs), [PiDiscovery.cs](server/src/X360NetDrive.Server/Pis/PiDiscovery.cs), [PiAddress.cs](server/src/X360NetDrive.Server/Pis/PiAddress.cs) |
| Handshake | Proves to the Pi that the server holds the key, checks that the Pi does, and offers the drive. | [PiLink.cs](server/src/X360NetDrive.Server/Pis/PiLink.cs) |
| Block server | Answers the Pi kernel's block reads from the disk, and zeros from the padding after it. | [NbdServer.cs](server/src/X360NetDrive.Server/Pis/NbdServer.cs) |
| Pi link key | The shared secret validated for discovery and both handshake signatures. | [SharedKey.cs](server/src/X360NetDrive.Server/Pis/SharedKey.cs) |
| Web UI key | A separate persisted key for browser sign-in, generated with the Pi link key on first start. | [ServerSettingsStore.cs](server/src/X360NetDrive.Server/ServerSettingsStore.cs), [BasicAuth.cs](server/src/X360NetDrive.Server/Http/BasicAuth.cs) |
| Pi provisioning | Builds a ZIP with the Pi link key and safely escaped Wi-Fi settings from the authenticated POST form. | [PiSetupPage.cs](server/src/X360NetDrive.Server/Http/PiSetupPage.cs) |
| Wire contract | JSON of the health and manifest pages. | [ExportContracts.cs](server/src/X360NetDrive.Server/Http/ExportContracts.cs), [ExportEndpoints.cs](server/src/X360NetDrive.Server/Http/ExportEndpoints.cs) |
| Library page | The read-only page of games and Pis, and the sign-in it shares with the manifest. | [LibraryPage.cs](server/src/X360NetDrive.Server/Http/LibraryPage.cs), [LibraryPageHtml.cs](server/src/X360NetDrive.Server/Http/LibraryPageHtml.cs), [BasicAuth.cs](server/src/X360NetDrive.Server/Http/BasicAuth.cs) |
| Options and settings | The command line is read once and checked strictly. Pi and web UI keys and optional Pi addresses are persisted in the cache's `server-settings.json`; the authenticated page updates Pi settings immediately. | [ServerOptions.cs](server/src/X360NetDrive.Server/ServerOptions.cs), [ServerSettingsStore.cs](server/src/X360NetDrive.Server/ServerSettingsStore.cs) |

Layers, from the outside in: `Http` (the pages) and `Pis` (everything that
talks to a Pi) both read the `Library` (the domain above). `Library` builds on
the format code: `God` (GOD/SVOD packages and the STFS header layout), `Iso`
(XDVDFS and XEX readers), `Fat` (the FAT32 image) and `Storage` (the virtual
file tree everything reads through). Format code never depends on `Library`.

On the Pi, the agent in `rpi/agent` is four small files: `discovery.go`
(answers the server's broadcast), `link.go` (listens, runs the handshake,
serves one server at a time), `nbd_linux.go` (hands the connection to the
kernel block device and waits for it to end) and `usb.go` (attaches and
detaches the USB gadget). `main.go` reads the key and starts them.

Output formats are pinned by tests rather than by comment:
`GoldenImageTests` hashes whole FAT32 and SVOD outputs, `ExportContractTests`
fixes the JSON property names, and the disk geometry shared with the Pi
(4096-byte sectors, 16 TiB minus one sector) is checked by
`DiskGeometryContractTests`. The handshake signatures and the discovery reply
are checked against the same fixed examples on both sides: `PiLinkTests` on
the server, `TestLinkMACMatchesTheServer` and
`TestDiscoveryReplyMatchesTheServer` on the Pi. Change a format deliberately
and update the matching test. All of these run on every push and pull request
([ci.yml](.github/workflows/ci.yml)); a release runs the same workflow first.

## Pi link

### Finding Pis

Every few seconds the server broadcasts a fresh random nonce on each local IPv4
network (UDP port 49832). A Pi answers `port:address:mac`, where the MAC is
HMAC-SHA256 over the nonce, the port and the address, keyed with the shared
key. The server connects to the address the Pi signed, not to wherever the
answer came from, so relaying a genuine answer points the server nowhere new.
Answers without a valid MAC are ignored. With manual addresses set in the UI,
the server skips the broadcast and uses those addresses.

Each Pi found is served independently, so one server supplies any number of
Pis. A Pi whose connection ended is connected again on the next round. A Pi
that answered but refused (another key, busy with another server, drive would
not start) is left alone for half a minute before the next attempt. A
discovered Pi that has no connection and has not answered for ten minutes is
dropped from the list; Pis named manually stay listed.

### Handshake

The server opens a TCP connection to the Pi (port 49833). Integers are
big-endian:

```text
server: "X360NBD1" | server nonce (32)
pi:     pi nonce (32) | HMAC(key, "x360-netdrive pi" | server nonce | pi nonce)
server: drive bytes (8) | sector bytes (4) |
        HMAC(key, "x360-netdrive server" | server nonce | pi nonce | drive bytes | sector bytes)
pi:     status (1): 0 serving, 1 busy with another server, 2 could not start the drive
```

Each end signs a nonce the other chose, so a recorded exchange cannot be
replayed, and the two signatures carry different labels, so neither end can
answer a challenge by echoing it. The Pi does nothing for a server that fails
this, and decides whether it is busy only afterwards, so a host without the
key can neither learn anything nor occupy the Pi. The whole exchange has a
ten-second limit. The Pi accepts only 4096-byte sectors and a drive of whole
sectors up to 16 TiB minus one sector.

The key authenticates the two ends. The disk data that follows is neither
encrypted nor signed.

### Blocks and USB

After status 0 the connection carries the transmission phase of the NBD
protocol, with the Pi's kernel as the client and the server answering: the
agent gives the connected socket to `/dev/nbd0` (read-only, 4096-byte logical
sectors) and the kernel sends its reads straight to the server. No user-space
process on the Pi touches the data, and nothing else is installed for it: no
`nbdkit`, `nbd-client` or `curl`. The server answers up to four reads at once.
A block it cannot read is answered with an I/O error and the connection carries
on.

The drive has the fixed size the Xbox sees whatever the library holds:
4,398,046,507,008 bytes for a library that fits, 17,592,186,040,320 bytes for a
larger one. The server answers reads beyond its disk with zeroes; the partition
and filesystem are not expanded.

Once the first sector reads back with a partition table, the agent raises the
device's read-ahead from the kernel's 128 KiB to 1 MiB (best effort), so a
sequential read by the Xbox is fetched ahead of it, and loads `g_mass_storage`
for one read-only mass-storage interface. Its USB serial comes from the Pi's
device-tree serial; vendor, product and manufacturer fields are fixed in the
agent. The USB descriptor serial, FAT volume ID, Xbox drive name, and Aurora
device ID are distinct concepts and should not be assumed equivalent. On a Pi
Zero 2 W over 2.4 GHz Wi-Fi, sequential reads measured 2.0-2.5 MB/s with the
kernel's 128 KiB read-ahead, 4.6-5.0 MB/s with 1 MiB and 5.3 MB/s with 4 MiB;
raising the largest request the kernel sends (`max_sectors_kb`) above its
128 KiB default was slower, so the agent leaves it alone.

When the connection ends, whichever side ends it, the agent removes the gadget
and clears the device, and is ready for the next server. TCP keepalive on both
ends notices a peer that vanished without closing within about half a minute,
and the kernel gives up on a read the server has not answered in a minute.

The kernel abandons the device if a signal reaches the thread that waits on
it, and the agent receives one whenever a child process such as `modprobe`
exits, so that wait runs on a thread with all signals blocked
(`runDevice` in `nbd_linux.go`).

A 4 KiB-sector test disk allowed Xbox
file reads but an extracted ISO game failed to launch from it, including below
2 TiB. Generated Juiced 2 GOD gameplay was subsequently user-confirmed on a
small 4K disk. A modified Xbox read a GOD data file above 2 TiB and synthetic
files near 16 TiB, but original Xbox gameplay and game launches above 4 TiB
remain unverified. The near-16 TiB probe scanned roughly 2 GiB of FAT metadata
over Wi-Fi before it became available. Those trials used the earlier data path,
in which the Pi fetched the disk over HTTP. With this one, a Pi Zero 2 W
attached to a modified Xbox was found by broadcast, the Xbox listed a 21-game
library, and GOD data read from the Pi's block device and back through the
Xbox matched the source byte for byte. Bayonetta, a generated GOD package,
was then launched from that drive.

Implementation: [link.go](rpi/agent/link.go),
[nbd_linux.go](rpi/agent/nbd_linux.go), [usb.go](rpi/agent/usb.go),
[discovery.go](rpi/agent/discovery.go).

## Lifecycle

The Pi stores nothing. On startup systemd runs the Wi-Fi script, which joins
the network named in `x360-netdrive.txt` using DHCP or the fixed address given
there, and the agent, which reads the key and waits. Just after boot the radio
has not scanned yet, so the script rescans a few times before it gives up on a
network it cannot see; systemd then runs it again after 15 seconds. There is no saved server,
so there is no USB drive until a server connects, and server and Pi can be
powered on in either order. On a Pi without a valid key the agent exits and is
not restarted, since only editing the SD card can change that.

The server connects to its Pis once the library is open. Stopping or
restarting the server closes the connections, the Pis detach their drives, and
the restarted server connects again; a changed library therefore reaches the
Xbox as a drive that was removed and reinserted. The library page lists each
Pi with what the server last saw. Neither that state nor discovery proves that
the Xbox has mounted or can launch a game.

Wi-Fi setup has its own retry policy; automatic recovery from every network failure is not guaranteed.

Implementation: [main.go](rpi/agent/main.go),
[x360-netdrive-wifi.sh](rpi/scripts/x360-netdrive-wifi.sh), and the
[systemd units](rpi/systemd/).

## Security and persistence boundaries

The Pi agent reads the key from bootfs and does not start if it is missing or
invalid. It opens no outbound connection, runs no web server and accepts
nothing from a peer that has not proved it holds the key. The agent runs as
root, because it configures a block device and loads a kernel module, under
systemd filesystem restrictions.

The server generates distinct Pi-link and web UI keys on first start and
persists them in the cache's `server-settings.json`; the web UI login is
printed at every startup, along with the available command options.
The library page and manifest use Basic authentication with the web UI key, and
the setup form accepts POST only. Plain HTTP does not
protect the sign-in or Wi-Fi settings download on the network. The health page
needs no sign-in. The Pi link authenticates its two ends but does not encrypt
or sign disk data. Use a trusted network, and do not expose any of this to the
internet. The boot configuration and downloaded setup ZIP contain Wi-Fi
credentials and the Pi link key and must be kept private.

Public image builds use a read-only root overlay and do not enable interactive
login or SSH; a private debug image provides separate access. Bootfs holds
persistent configuration outside the root overlay. The overlay reduces
write exposure but does not guarantee protection from corruption.

Implementation: [link.go](rpi/agent/link.go),
[SharedKey.cs](server/src/X360NetDrive.Server/Pis/SharedKey.cs),
[build_image.sh](rpi/build_image.sh), and
[prepare-public-image.sh](rpi/scripts/prepare-public-image.sh).

## Target design and open questions

Further design and validation are needed for:

- Stable Aurora device identity across reboots and library changes; identity
  inputs and a reliable mechanism are not yet established.
- The fixed-capacity and padding approach, FAT32 geometry, large libraries,
  resource usage, and behavior near capacity limits.
- Encryption and integrity of disk data in transit; the key currently
  authenticates the two ends only.
- Dynamic library updates, including consistency and safety while the Xbox
  is reading.

The public image and server artifacts must be rebuilt and released to include
repository changes; a deployed Pi or local working tree is not a published
release.
