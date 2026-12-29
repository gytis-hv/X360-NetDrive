# X360-NetDrive architecture

This document describes the implementation in the current repository revision,
not every published image. The [functional requirements](FRD.md) include
product targets as well as current behavior. Build and operating
instructions are in [BUILDING.md](BUILDING.md) and
[SETUP.md](SETUP.md).

## System overview

```text
                         control plane
  Browser --> server control UI --> Pi agent --> systemd services
                  |                                |
          saved game selection                  Pi bridge
                                                |
                         data plane             |
  X360 Net Server -- HTTP disk ranges -----------> NBD block device
                                                           |
                                                           v
  Xbox 360 <-------- USB mass-storage gadget <-------- /dev/nbd0
```

The server generates the FAT disk and serves it using the HTTP manifest
and range-read protocol. Generic WebDAV sources are not supported.

The Pi presents one read-only, removable USB mass-storage interface with one
LUN. The Xbox assigns its visible drive name and may change it on reconnect.
USB visibility does not prove that a launcher can run every title.

## Host server

The required .NET server, **X360 Net Server**, indexes one ISO or a library
of ISOs at startup and projects them as GOD packages backed by the original
files. It builds a virtual file tree rather than making a complete extracted
copy. Xbox 360 projections use content type `00007000`; original Xbox XDVDFS
images use `00005000`. Extracted `Games/` views are not exported. The server
reports exclusions and warnings and assigns a library snapshot identifier.
Changes to the library require a server restart and Pi reconnect. Detecting or
generating a package does not establish launchability.

An optional `--god-root` is scanned for existing GOD header and `.data`
pairs. The server validates SVOD metadata, consecutive parts, declared count
and total size, and merges their unchanged file-backed nodes into
`Content/0000000000000000/<TitleID>/<ContentType>/`. It reports malformed
or duplicate packages; it does not verify digital signatures, hashes or licenses.
Header and part identities participate in the snapshot.
The same scan imports standalone STFS content, including arcade games, add-ons
and title updates, into their native content type directories. `--library-root`
uses one source directory for both ISO and content scans. Package presence does
not prove licensing or launch compatibility. The automatic default and each
chosen version set must fit one FAT32 disk; each file is limited to
4,294,967,295 bytes. A catalog and selection API create immutable snapshots,
including imported content matching selected nonzero title IDs. Existing
snapshots remain readable until shutdown, subject to 128 distinct selections
per run.

The automatic library includes
versions with distinct package paths, including incomplete and unconfirmed sets
with warnings. The UI chooses among path-conflicting versions;
an empty explicit selection means automatic defaults, not unmount. Independent
per-source trees preserve colliding native paths until selection. Declared GOD
execution metadata, the SVOD descriptor, part count and size determine duplicate
identity; canonicalization prefers existing GOD packages. It does not hash-verify
imported payloads or equate matching title IDs. Confirmed ISO disc-set metadata
is retained when a native GOD is canonical; complete unique native disc-number,
version/count and media-ID sets can also be grouped. Unconfirmed variants remain
separate. Xbox dashboards may merge versions sharing a title ID.

Automatic mode retains source-fingerprinted hash indexes with SHA-256 integrity
footers, publishing each through a unique staging file and final rename. Cache
reuse verifies the index, not the source payload; source files must remain
immutable while exported. Initial indexing reads all ISO game partitions and
needs roughly 0.49% additional storage. Each restart still opens sources for
metadata and reads the cached indexes to verify their checksums, so a warm
startup can take time even when no full ISO rehash is needed.
Invalid caches are reported as source exclusions and must be rebuilt explicitly.

The server exposes:

| Endpoint | Current purpose |
| --- | --- |
| `/health` | Readiness and indexing counts. |
| `/` | JSON manifest with the snapshot disk path, games, exclusions, and warnings. |
| `/exports/<snapshot>/disk` | Read-only, range-addressable virtual MBR/FAT32 disk; geometry is declared in the manifest. |
| `/catalog` | Games, automatic defaults, and version groups. |
| `/selections` | Creates or reuses a read-only chosen-version snapshot. |

The disk is generated on demand from the same virtual tree: the server
constructs partition and FAT metadata and maps data extents to virtual files.
The manifest declares `sectorBytes: 4096`, with an experimental
16 TiB-minus-one-sector ceiling and 64 KiB clusters. Other sector geometries
and the old `--sector-bytes` option are rejected.
Filesystem overhead reduces usable capacity. Synthetic files were read on a
modified Xbox at up to 15.998 TiB; game launches above 4 TiB remain unverified.
Capacity planning,
disk metadata and manifest geometry agree; the geometry participates in the
snapshot identity. See [automatic-library setup](SETUP.md#automatic-god-library).
Its FAT volume ID is derived from the snapshot; this ID is not proven to be
the Aurora device ID. Experimental GOD/SVOD projection and its cache do not
establish launcher compatibility.

Implementation: [Program.cs](server/src/X360NetDrive.Server/Program.cs),
[IsoLibrary.cs](server/src/X360NetDrive.Server/Library/IsoLibrary.cs),
[ExistingGodPackage.cs](server/src/X360NetDrive.Server/God/ExistingGodPackage.cs),
[DiskEndpoint.cs](server/src/X360NetDrive.Server/Http/DiskEndpoint.cs),
and [Fat32Disk.cs](server/src/X360NetDrive.Server/Fat/Fat32Disk.cs).

## Pi data path

### Source selection and discovery

The agent requests the selected snapshot from the server and checks its
same-origin URL, read-only flag, logical sector size and aligned size before connecting.
It accepts only 4096-byte disks up to 16 TiB minus one sector when the
manifest declares a GOD-only export; older 512-byte manifests are rejected.
It supports one selection-mode disk, not card-configured or multi-volume
sources.

### X360 Net Server disk path

The agent obtains the snapshot URL from the X360 Net Server selection API.
`nbdkit`'s curl plugin reads the disk using HTTP byte ranges. The server,
rather than the Pi, constructs its FAT32 layout.

### Common NBD and USB stages

For the server disk, the bridge first starts a raw NBD export. The
`x360-nbd-size.py` helper negotiates with that export and rejects an empty,
unaligned, or oversized source. A
second `nbdkit` instance uses the NBD plugin and truncate filter to present
4,398,046,507,008 bytes for 4K sources that fit. Larger sources
use 17,592,186,040,320 bytes. Reads beyond the source return zeroes; the
original partition and filesystem are not expanded.
The source is not truncated to fit. A 4 KiB-sector test disk allowed Xbox
file reads but an extracted ISO game failed to launch from it, including below
2 TiB. Generated Juiced 2 GOD gameplay was subsequently user-confirmed on a
small 4K disk. A modified Xbox read a GOD data file above 2 TiB and synthetic
files near 16 TiB, but original Xbox gameplay and game launches above 4 TiB
remain unverified. The near-16 TiB probe scanned roughly 2 GiB of FAT metadata
over Wi-Fi before it became available.

`nbd-client` connects the padded export to `/dev/nbd0` using 4096-byte logical
sectors, and the bridge uses
`g_mass_storage` for one read-only mass-storage interface. Its USB
serial comes from the Pi's device-tree serial; vendor,
product, and manufacturer fields are currently fixed in the script. The USB
descriptor serial, FAT volume ID, Xbox drive name, and Aurora device ID are
distinct concepts and should not be assumed equivalent.

Implementation: [x360-netdrive.sh](rpi/scripts/x360-netdrive.sh),
[x360-nbd-size.py](rpi/scripts/x360-nbd-size.py).

## Control plane and lifecycle

The server hosts the game-selection page and stores its last accepted
selection. The Pi control service is an agent without a web UI. The server
discovers the agent by an IPv4 UDP broadcast and
verifies an HMAC challenge using a preconfigured shared token; an explicit Pi
URL is available when broadcast cannot cross the network. The server sends
authenticated mount requests to the agent, which preflights them before
reconnecting USB. The browser confirms the Xbox is idle. Neither the service
status nor discovery proves that the Xbox has mounted or can launch a game.

The selected server origin and game IDs are stored in
`/boot/firmware/x360-netdrive/selection.json`; no selection means no USB disk.
Legacy profiles and card-configured server URLs are not migrated.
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

Before interrupting USB, the agent asks the server to build and validate the
selected snapshot. The source service recreates the same selection when it
starts; an unavailable or changed catalog is reported instead of silently
substituting another game.

For a source switch, the controller preflights the prospective selection,
stops USB and the source, persists the new selection, and requests startup if
a source remains selected. This disconnects the Xbox drive. A failure after
the stop can leave USB detached or a saved selection not yet active; service
status and logs must be checked. A successful unmount request clears the Pi's
saved selection; the server retains its saved choice if the separate unmount
action is used. The current page exposes only Apply: an empty choice list
applies automatic defaults, so the page does not provide an unmount action.

Implementation: [main.go](rpi/control/main.go),
[selection.go](rpi/control/selection.go), and the
[systemd units](rpi/systemd/).

## Security and persistence boundaries

The Pi agent reads its per-device token from bootfs and refuses to start if it
is missing or invalid. The server control page uses Basic authentication and a
CSRF token with origin checks. The agent authenticates control requests using
the same preconfigured token. The Pi service runs with
systemd filesystem and privilege restrictions but can invoke systemd actions.

Plain HTTP does not protect the token on the network. Server disk, catalog,
and selection endpoints remain unauthenticated. Use a trusted network or
HTTPS, and do not expose these services to the internet. The boot configuration
contains Wi-Fi credentials and must be kept private.

Public image builds use a read-only root overlay and do not enable interactive
login or SSH; a private debug image provides separate access. Bootfs holds
persistent configuration outside the root overlay. The overlay reduces
write exposure but does not guarantee protection from corruption.

Implementation: [agent.go](rpi/control/agent.go),
[build_image.sh](rpi/build_image.sh), and
[prepare-public-image.sh](rpi/scripts/prepare-public-image.sh).

## Target design and open questions

The server-generated FAT disk uses HTTP range reads. Existing WebDAV settings
are not converted or deleted automatically.

In one hardware trial with 157 games, the Pi-generated WebDAV disk reached
FAT preparation and USB attachment after about seven and a half minutes.
Available memory fell below 46 MiB during startup and the Pi became slow to
respond; the trial was stopped and the HTTP source restored. The trial did not
verify that the full WebDAV-backed library could be read by the Xbox.

Further design and validation are needed for:

- Stable Aurora device identity across reboots and selection switches; identity
  inputs and a reliable mechanism are not yet established.
- The fixed-capacity and padding approach, FAT32 geometry, large libraries,
  resource usage, and behavior near capacity limits.
- Server authentication and transport protection; requirements and mechanisms
  have not yet been decided.
- Dynamic library updates, including consistency and safety while the Xbox
  is reading.

The public image and server artifacts must be rebuilt and released to include
repository changes; a deployed Pi or local working tree is not a published
release.
