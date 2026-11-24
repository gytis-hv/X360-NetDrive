# X360-NetDrive architecture

This document describes the current repository implementation, including
uncommitted work. It is not a description of every published image. The
[functional requirements](FRD.md) describe the agreed X360 Net Server-only
direction. Build and operating
instructions are in [BUILDING.md](BUILDING.md) and
[SETUP.md](SETUP.md).

## System overview

```text
                         control plane
  Browser -- HTTP --> Pi Go controller --> systemd services
                           |                    |
                           |              source and USB control
                           v                    v
                  saved profiles           Pi bridge
                                                |
                         data plane             |
  X360 Net Server -- HTTP disk ranges -----------> NBD block device
                                                           |
                                                           v
  Xbox 360 <-------- USB mass-storage gadget <-------- /dev/nbd0
```

The server generates the FAT disk and serves it using the HTTP manifest
and range-read protocol. Generic WebDAV sources are not supported.

The Pi presents one or more read-only, removable USB mass-storage interfaces,
each with one LUN. Only one server is active at a time; the tested Xbox did not
enumerate additional LUNs but did enumerate two distinct interfaces. The Xbox
assigns visible drive names and may change them on reconnect.
USB visibility does not prove that a launcher can run every title.

## Host server

The required .NET server, **X360 Net Server**, indexes one ISO or a library
of ISOs at startup. It builds an in-memory
virtual file tree backed by reads from the original ISOs, rather than making
a complete extracted copy. The default game layout and collision rules are
specified in [FRD.md](FRD.md#x360-net-server-iso-folder-layout). The server
reports excluded files and warnings and uses a library snapshot identifier.
Changes to the library currently require a server restart and Pi reconnect.
The same ISO scan recognizes original Xbox XDVDFS images via `default.xbe` and
projects them under `Games/Original/`, using the XBE certificate title and ID.
Xbox 360 ISOs continue to use `Games/ISOs/` by default. Generating GOD from
original Xbox ISOs is unsupported; detecting an image does not establish launchability.

An optional `--god-root` is scanned for existing GOD header and `.data`
pairs. The server validates SVOD metadata, consecutive parts, declared count
and total size, and merges their unchanged file-backed nodes into
`Content/0000000000000000/<TitleID>/<ContentType>/`. It reports malformed
or duplicate packages; it does not verify digital signatures, hashes or licenses.
Header and part identities participate in the snapshot. ISO-derived GOD
generation via `--god true` is separate and takes precedence on path collision.
The same scan imports standalone STFS content, including arcade games, add-ons
and title updates, into their native content type directories. `--library-root`
uses one source directory for both ISO and content scans. Package presence does
not prove licensing or launch compatibility. Valid ISO and content items are
ordered by relative source path and split into up to seven volumes. Each
successive volume has a 64 MiB lower capacity limit. The server
fails if a single item cannot fit its assigned volume or the volume limit is exceeded. Packages
and ISO-derived views are kept whole. FAT32 still
limits each file to 4,294,967,295 bytes.

The server exposes:

| Endpoint | Current purpose |
| --- | --- |
| `/health` | Readiness and indexing counts. |
| `/` | JSON manifest with the snapshot disk path, games, exclusions, and warnings. |
| `/exports/<snapshot>/disk` | Read-only, range-addressable virtual MBR/FAT32 disk with 512-byte logical sectors. |
| `/exports/<snapshot>/disk-<n>` | A numbered disk in a multi-volume library; listed in the manifest's `disks` array. |

The disk is generated on demand from the same virtual tree: the server
constructs partition and FAT metadata and maps data extents to virtual files.
The manifest declares `sectorBytes: 512`; the snapshot layout version
distinguishes this geometry from the previous 4 KiB disk.
Its FAT volume ID is derived from the snapshot; this ID is not proven to be
the Aurora device ID. Experimental GOD/SVOD projection and its cache are
optional and do not establish launcher compatibility.

Implementation: [Program.cs](server/src/X360NetDrive.Server/Program.cs),
[IsoLibrary.cs](server/src/X360NetDrive.Server/Library/IsoLibrary.cs),
[ExistingGodPackage.cs](server/src/X360NetDrive.Server/God/ExistingGodPackage.cs),
[DiskEndpoint.cs](server/src/X360NetDrive.Server/Http/DiskEndpoint.cs),
and [Fat32Disk.cs](server/src/X360NetDrive.Server/Fat/Fat32Disk.cs).

## Pi data path

### Source selection and discovery

The controller checks the selected server manifest for a valid same-origin
read-only snapshot disk URL. Card-only settings use the same discovery. A
512-byte snapshot URL is resolved to the server root before discovery. The Pi
validates the endpoint and sector size together and rejects 4 KiB-sector
servers. WebDAV
profiles remain saved but cannot connect; select an X360 Net Server instead.

### X360 Net Server disk path

The controller discovers snapshot URLs from the X360 Net Server manifest.
`nbdkit`'s curl plugin reads each disk using HTTP byte ranges. The server,
rather than the Pi, constructs its FAT32 layout.

### Common NBD and USB stages

For the server disk, the bridge first starts a raw NBD export. The
`x360-nbd-size.py` helper negotiates with that export and rejects an empty,
non-512-byte-aligned, or oversized source. A
second `nbdkit` instance uses the NBD plugin and truncate filter to present
2,199,023,255,040 bytes (2 TiB minus one sector) for the first volume and
64 MiB less for each successive volume. Reads beyond the
source return zeroes; the original partition and filesystem are not expanded.
The source is not truncated to fit. A 4 KiB-sector test disk allowed Xbox
file reads but an ISO game failed to launch from it, including below 2 TiB.

`nbd-client` connects each padded export to its own NBD device. For one volume
the bridge uses `g_mass_storage`; for multiple volumes it uses configfs to
create a separate read-only mass-storage interface for each device. Its USB
serial comes from the Pi's device-tree serial; vendor,
product, and manufacturer fields are currently fixed in the script. The USB
descriptor serial, FAT volume ID, Xbox drive name, and Aurora device ID are
distinct concepts and should not be assumed equivalent. A 64 MiB difference
produced distinct Aurora IDs in a two-volume test; identity for three to seven
volumes and across server switches remains unverified.

Implementation: [x360-netdrive.sh](rpi/scripts/x360-netdrive.sh),
[x360-nbd-size.py](rpi/scripts/x360-nbd-size.py).

## Control plane and lifecycle

The lightweight Go controller serves HTML forms and CSS without a frontend
runtime. Users add and remove profiles, select or unmount a source, reconnect
it, and temporarily attach or detach USB. The page shows desired selection,
systemd state, and recent logs; it cannot establish that the Xbox has
successfully mounted the disk.

Persistent profiles and the selected server are stored in
`/boot/firmware/x360-netdrive/servers.json`. The version-1 format retains eight
legacy assignment fields, but only one server assignment is accepted. A sole
older assignment selects that server's volumes; multiple assignments are reported
as an error. When the file is absent, card settings select the server.
The runtime `source.conf`, NBD socket, and device list are kept under
`/run/x360-netdrive`; they are regenerated rather than being the persistent
source of truth.

On startup, systemd brings up Wi-Fi and the source service. The source
service runs the controller's `--prepare-sources` mode to resolve the saved
selection, then starts the bridge. The USB service requires the source service
and attaches the gadget only when a device is recorded. No selected managed
source means no USB media. Wi-Fi setup has its own retry policy; source
discovery and startup failures are surfaced, and automatic recovery from every
network or server failure is not guaranteed.

For a source switch, the controller preflights the prospective selection,
stops USB and the source, persists the new selection, and requests startup if
a source remains selected. This disconnects the Xbox drive. A failure after
the stop can leave USB detached or a saved selection not yet active; service
status and logs must be checked. Temporary USB detach leaves the selection and
source in place, while unmounting clears the saved selection.

Implementation: [main.go](rpi/control/main.go),
[servers.go](rpi/control/servers.go), and the
[systemd units](rpi/systemd/).

## Security and persistence boundaries

The control service reads its per-device admin token from bootfs and refuses
to start if the token is missing or invalid. Browser sign-in uses server-side
sessions, HttpOnly/SameSite cookies, and CSRF/origin checks; Basic
authentication remains available to command-line clients. The control service
runs with systemd filesystem and privilege restrictions but can invoke the
relevant systemd actions.

Plain HTTP does not protect the token or session on the network. The current
X360 Net Server has no authentication. Use a trusted network or the
documented HTTPS proxy arrangement, and do not expose these services to the
internet. The boot configuration contains Wi-Fi credentials and must be kept
private.

Public image builds use a read-only root overlay and do not enable interactive
login or SSH; a private debug image provides separate access. Bootfs holds
persistent configuration outside the root overlay. The overlay reduces
write exposure but does not guarantee protection from corruption.

Implementation: [auth.go](rpi/control/auth.go),
[build_image.sh](rpi/build_image.sh), and
[prepare-public-image.sh](rpi/scripts/prepare-public-image.sh).

## Target design and open questions

The server-generated FAT disk uses the existing HTTP manifest and range-read
protocol. Existing WebDAV settings need replacement with a server base URL;
they are not converted or deleted automatically.

In one hardware trial with 157 games, the Pi-generated WebDAV disk reached
FAT preparation and USB attachment after about seven and a half minutes.
Available memory fell below 46 MiB during startup and the Pi became slow to
respond; the trial was stopped and the HTTP source restored. The trial did not
verify that the full WebDAV-backed library could be read by the Xbox.

Further design and validation are needed for:

- Stable Aurora device identity per saved server profile across reboots and
  source switches. Per-position capacity removes one observed variable, but identity
  inputs and a reliable mechanism are not yet established.
- The fixed-capacity and padding approach, FAT32 geometry, large libraries,
  resource usage, and behavior near capacity limits.
- Server authentication and transport protection; requirements and mechanisms
  have not yet been decided.
- Control-page SSH enablement, key upload or generation, HTTPS provisioning
  for private-key downloads, key recovery, and login log retention.
- Dynamic library updates, including consistency and safety while the Xbox
  is reading.

The public image and server artifacts must be rebuilt and released to include
repository changes; a deployed Pi or local working tree is not a published
release.
