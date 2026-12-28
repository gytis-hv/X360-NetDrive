# X360-NetDrive

X360-NetDrive uses a Raspberry Pi Zero 2 W to expose network-hosted Xbox 360
content as read-only USB mass storage over Wi-Fi. **X360 Net Server** builds a
virtual FAT32 disk from an ISO library and streams disk blocks to the Pi using
the project's HTTP-based protocol; it does not create a full disk image.
Xbox 360 ISOs appear by default under `Games/ISOs/`, and original Xbox ISOs under
`Games/Original/`. Existing GOD, arcade and other STFS content packages can
also be exposed in their native `Content/0000000000000000/` layout.

The current repository supports X360 Net Server only, not generic WebDAV sources.
Older published artifacts may still contain the WebDAV path.

The Pi exposes a server-selected set of games as one read-only USB drive.
The default selection must fit one FAT32 volume just under 2 TiB. The Pi runs a small
authenticated agent; the server discovers it on the local network.
See [server-controlled selection](SETUP.md#server-controlled-selection).

The server control page offers searchable card and list views. In normal
selection mode it groups games and lets you select one version of each.
Matching playable discs are selected
together when their disc-set metadata is unambiguous. It displays
locally available game details and embedded Xbox 360 or package PNG icons;
missing icons use a text-only card. Original Xbox icons are not yet extracted.
No metadata or artwork is downloaded.
The selection page lists matching local add-ons and automatically exposes
supported packages found in install-disc ISOs. Automatic-library mode also
exposes installer discs as fallbacks, using descriptive source-based names for
generated GOD packages; conflicting package paths still require a choice.
Xbox recognition, licensing and
edition compatibility vary; the packages remain read-only.

It does not sign or license game content. Stock consoles remain subject to
normal content restrictions. Direct `default.xex` launch has been tested on
a modified console; one existing GOD game also launched. For generated GOD,
Juiced 2: HIN gameplay was user-confirmed on both 512-byte and 4K FAT32 exports.
Original Xbox GOD gameplay remains unverified. A modified Xbox read and verified
a GOD data file above 2 TiB; a reported Rambo gameplay session did not independently
confirm which copy was running.
Generating GOD/SVOD projections from ISOs is experimental.
An opt-in [standalone GOD / 4K hardware profile](SETUP.md#standalone-god--4k-hardware-experiment)
supports Xbox 360 and original Xbox ISO projections without changing normal
512-byte selection exports; compatibility remains experimental and title-specific.
The experimental [automatic GOD library](SETUP.md#automatic-god-library)
extends this to the normal Pi control path: versions with distinct package paths
are included automatically, the UI resolves actual path conflicts, and 4K FAT32 allows one disk up to
16 TiB minus one sector before filesystem overhead. A modified Xbox verified
synthetic file reads near 16 TiB, but game launches above 4 TiB remain unverified.
Matching declared GOD payload/execution metadata keeps
one canonical source, preferring an existing GOD over a generated projection.
Initial ISO hashing is expensive; automatic mode preserves its hash cache across
restarts. This opt-in mode does not remove console licensing or backwards-compatibility
requirements.

## Documentation

- [Functional requirements](FRD.md): draft release targets and open decisions.
- [Architecture](ARCHITECTURE.md): current data paths, lifecycle, and planned changes.
- [Build and test](BUILDING.md): build the server and Raspberry Pi image from source.
- [Prepare and use](SETUP.md): flash, configure, connect, operate, and troubleshoot.
- [Server control](SETUP.md#server-controlled-selection): select games and reconnect the Pi.
- [GitHub releases](BUILDING.md#github-releases): tagged builds and downloadable artifacts.
- [Server third-party notices](server/THIRD_PARTY_NOTICES.md): dependency licenses
  included with server builds and published output.

## Requirements

- Raspberry Pi Zero 2 W, microSD card (8 GB or larger), and a data-capable
  micro-USB cable.
- A 2.4 GHz Wi-Fi network and a reachable host running X360 Net Server.
- A trusted network: disk and catalog endpoints are unauthenticated, and HTTP
  sends control credentials without encryption. Do not expose them to the internet.

Use only content you are entitled to use.

## Repository

- [server/](server/) contains X360 Net Server and its .NET tests.
- [rpi/](rpi/) contains the Pi image builder, bridge, configuration, and tests.

The server and Pi image are built separately. Updating source or a running
device does not update an existing image; rebuild and reflash to include changes.

The project itself does not yet have a declared license. Third-party components
retain their own licenses; the Pi image includes Raspberry Pi OS and other packages
whose obligations are separate from the server notices.
