# X360-NetDrive

X360-NetDrive uses a Raspberry Pi Zero 2 W to expose network-hosted Xbox
content as read-only USB mass storage over Wi-Fi. **X360 Net Server** projects
supported Xbox 360 and original Xbox ISOs as experimental Games on Demand
(GOD) packages and combines them with existing GOD and other STFS packages in
their native `Content/0000000000000000/` layout. It builds a virtual FAT32
disk and serves its blocks to the Pi on demand without creating a full disk image.

The server exposes everything it can. When two
sources produce the same package path one is exposed and the other is reported
as excluded. The Pi exposes the resulting library as one read-only USB drive.

The Pi is passive and holds no state: its SD card carries only Wi-Fi and
address settings and a key. The server finds every Pi on its network that
holds the same key, or is told their addresses, connects to each one and
serves the library; a Pi accepts a server only after both have proved they
hold the key. The server generates and saves this Pi link key, then offers
downloadable SD-card setup files. Its web UI has a separate password, printed
at startup. Pi keys and optional manual addresses can be changed on that page.
One server can supply several Pis.
See [Connecting Pis](SETUP.md#connecting-pis).

If no library source is specified, the server recursively scans its current
working directory for ISOs and supported content. Use `--library-root` to
choose a different library folder.

The server's library page offers searchable card and list views. It displays
locally available game details and embedded Xbox 360 or package PNG icons;
missing icons use a text-only card. Original Xbox icons are not yet extracted.
No metadata or artwork is downloaded.
Supported standalone add-ons and title updates are exposed, as are downloadable
content packages found in install-disc ISOs; the page lists each under its game. The
server also exposes installer discs as fallbacks, using descriptive
source-based names for generated GOD packages.
Xbox recognition, licensing and
edition compatibility vary; the packages remain read-only.

It does not sign or license game content. Stock consoles remain subject to
normal content restrictions. One existing GOD game launched on a modified
console. For generated GOD, Juiced 2: HIN gameplay was user-confirmed on both
512-byte and 4K FAT32 exports.
Those results predate the current server-to-Pi link. With that link a Pi
Zero 2 W attached to a modified Xbox was found by the server, the Xbox listed
a 21-game library, game data read back through the Xbox matched the
source byte for byte, and Bayonetta (generated GOD) launched from that drive.
Original Xbox GOD gameplay remains unverified. A modified Xbox read and verified
a GOD data file above 2 TiB; a reported Rambo gameplay session did not independently
confirm which copy was running.
The [automatic GOD library](SETUP.md#automatic-god-library) is experimental and
uses 4K FAT32 only, allowing one disk up to 16 TiB minus one sector before
filesystem overhead.
A modified Xbox verified synthetic file reads near 16 TiB, but game launches
above 4 TiB remain unverified.
Matching declared GOD payload/execution metadata keeps
one canonical source, preferring an existing GOD over a generated projection.
Initial ISO hashing is expensive; the server keeps its hash and metadata
caches across restarts, so later starts do not read the images again.
This does not remove console licensing or backwards-compatibility
requirements.

## Documentation

- [Functional requirements](FRD.md): draft release targets and open decisions.
- [Architecture](ARCHITECTURE.md): the server, the server-to-Pi link, lifecycle, and open questions.
- [Build and test](BUILDING.md): build the server and Raspberry Pi image from source.
- [Prepare and use](SETUP.md): flash, configure, connect, operate, and troubleshoot.
- [Connecting Pis](SETUP.md#connecting-pis): the shared key, discovery, fixed addresses and ports.
- [GitHub releases](BUILDING.md#github-releases): tagged builds and downloadable artifacts.
- [License](LICENSE): MIT license for the project.
- [Server third-party notices](server/THIRD_PARTY_NOTICES.md): dependency licenses
  included with server builds and published output.

## Requirements

- Raspberry Pi Zero 2 W, microSD card (8 GB or larger), and a data-capable
  micro-USB cable.
- A 2.4 GHz Wi-Fi network and a host on it running X360 Net Server.
- A trusted network: server and Pi authenticate each other with a shared key,
  but disk data is not encrypted. HTTP sends the web UI password and downloaded
  Wi-Fi setup data without encryption. Do not expose either to the internet.

Use only content you are entitled to use.

## Getting started

1. Build the server from this revision and prepare a Pi image as described in
   [Prepare and use](SETUP.md#2-flash-the-pi-image). The published
   [v0.5.0-alpha.1](https://github.com/gytis-hv/X360-NetDrive/releases/tag/v0.5.0-alpha.1)
   predates the GOD-only, 4K-only server; use its tagged documentation for that release.
2. Start the server with the [automatic GOD library](SETUP.md#automatic-god-library).
   It scans in the background. Save the web UI password printed at startup.
3. Sign in to the server page, enter the Wi-Fi details, and download the Pi
   setup ZIP. Copy both files to the Pi card's `bootfs` partition.
4. Power the Pi from the Xbox's USB data port. The server finds it and the
   drive appears; the server page shows each Pi and what it is doing. Both the
   server and network must remain available while the drive is in use.

## Repository

- [server/](server/) contains X360 Net Server and its .NET tests.
- [rpi/](rpi/) contains the Pi image builder, agent, configuration, and tests.

The server and Pi image are built separately. Updating source or a running
device does not update an existing image; rebuild and reflash to include changes.

The project is licensed under MIT. Third-party components retain their own
licenses; the Pi image includes Raspberry Pi OS and other packages whose
obligations are separate from the server notices.
