# X360-NetDrive

X360-NetDrive uses a Raspberry Pi Zero 2 W to expose network-hosted Xbox
content as read-only USB mass storage over Wi-Fi. **X360 Net Server** projects
supported Xbox 360 and original Xbox ISOs as experimental Games on Demand
(GOD) packages and combines them with existing GOD and other STFS packages in
their native `Content/0000000000000000/` layout. It builds a virtual FAT32
disk and streams blocks to the Pi over HTTP without creating a full disk image.
Extracted `Games/ISOs/` and `Games/Original/` views are no longer exported.

The current repository supports X360 Net Server only, not generic WebDAV sources.
Older published artifacts may still contain the WebDAV path.

The server automatically includes versions with distinct package paths; the
control page resolves conflicts but cannot individually disable non-conflicting
games. The Pi exposes the resulting library as one read-only USB drive. It runs
an authenticated agent, discovered locally or configured by address. A fresh Pi
exports no drive until the library is applied.
See [server control](SETUP.md#server-controlled-selection).

The server control page offers searchable card and list views. It displays
locally available game details and embedded Xbox 360 or package PNG icons;
missing icons use a text-only card. Original Xbox icons are not yet extracted.
No metadata or artwork is downloaded.
The selection page lists matching local add-ons and automatically exposes
supported packages found in install-disc ISOs. It also exposes installer discs
as fallbacks, using descriptive source-based names for
generated GOD packages; conflicting package paths still require a choice.
Xbox recognition, licensing and
edition compatibility vary; the packages remain read-only.

It does not sign or license game content. Stock consoles remain subject to
normal content restrictions. One existing GOD game launched on a modified
console. For generated GOD, Juiced 2: HIN gameplay was user-confirmed on both
512-byte and 4K FAT32 exports.
Original Xbox GOD gameplay remains unverified. A modified Xbox read and verified
a GOD data file above 2 TiB; a reported Rambo gameplay session did not independently
confirm which copy was running.
The [automatic GOD library](SETUP.md#automatic-god-library) is experimental and
uses 4K FAT32 only, allowing one disk up to 16 TiB minus one sector before
filesystem overhead. An empty choice list applies automatic defaults; it does
not disconnect the drive.
A modified Xbox verified synthetic file reads near 16 TiB, but game launches
above 4 TiB remain unverified.
Matching declared GOD payload/execution metadata keeps
one canonical source, preferring an existing GOD over a generated projection.
Initial ISO hashing is expensive; the library preserves its hash cache across
restarts, but still reads metadata and verifies cached indexes at startup.
This does not remove console licensing or backwards-compatibility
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

## Getting started

1. Build the server from this revision and prepare a Pi image as described in
   [Prepare and use](SETUP.md#2-flash-the-pi-image). The published
   [v0.5.0-alpha.1](https://github.com/gytis-hv/X360-NetDrive/releases/tag/v0.5.0-alpha.1)
   predates the GOD-only, 4K-only server; use its tagged documentation for that release.
2. Configure Wi-Fi and the shared control token on the Pi and server. Start the
   [automatic GOD library](SETUP.md#automatic-god-library).
3. Power the Pi from the Xbox's USB data port, open the server's `/control`
   page, and apply the selection after confirming the Xbox is idle. Both the
   server and network must remain available while the drive is in use.

## Repository

- [server/](server/) contains X360 Net Server and its .NET tests.
- [rpi/](rpi/) contains the Pi image builder, bridge, configuration, and tests.

The server and Pi image are built separately. Updating source or a running
device does not update an existing image; rebuild and reflash to include changes.

The project itself does not yet have a declared license. Third-party components
retain their own licenses; the Pi image includes Raspberry Pi OS and other packages
whose obligations are separate from the server notices.
