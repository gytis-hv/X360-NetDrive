# X360-NetDrive functional requirements

Status: draft for review. These requirements describe the intended product;
they are not a claim that every feature has been implemented or verified.

## 1. Purpose and scope

X360-NetDrive lets an Xbox 360 access network-hosted content through a
Raspberry Pi presenting a USB storage device. The product includes a Pi image,
a browser-based library page, and a required **X360 Net Server**.
Source code and built releases are to be available on GitHub.

## 2. Supported environment

- **FR-01:** The bridge targets a Raspberry Pi Zero 2 W connected to an
  Xbox 360 by USB and to the network by Wi-Fi.
- **FR-02:** The bridge presents one read-only USB volume holding the whole
  library of the server that is connected to it.
- **FR-03:** The Xbox chooses the drive name, such as `USB0:`. X360-NetDrive
  does not guarantee that name.
- **FR-04:** The bridge does not bypass Xbox content restrictions or sign or
  license game content. Baseline file access on unmodified Xbox 360 consoles
  is a target and must not require Xbox-side patches; visibility and game
  launch compatibility are not guaranteed.

## 3. Content sources

- **FR-05:** A Pi is served only by X360 Net Server, using the project's
  server-to-Pi protocol. Generic WebDAV sources are out of scope.
- **FR-06:** The Pi is passive: it listens and never opens a connection. The
  server finds the Pis on its network, or uses configured Pi addresses, and
  connects to each one.
- **FR-07:** The server serves its library disk over that connection, and the
  Pi presents it as a single USB drive.
- **FR-08:** X360 Net Server scans a directory of ISO files, constructs the
  virtual FAT disk layout, and serves disk data on demand without creating
  a full extracted copy or disk image.
- **FR-09:** X360 Net Server reports excluded ISOs and warnings. For now, changes to
  the ISO library require restarting the server, which reconnects its Pis.
  Dynamic updates are a future requirement; their behavior and safety while
  the drive is in use remain to be defined.
- **FR-10:** ISOs are exposed as experimental GOD/SVOD packages, not as an
  emulated physical disc or extracted game folders.

The current implementation of the server-to-Pi protocol is a TCP connection
the server opens to the Pi: both ends prove they hold a shared key, and the
server then answers the Pi's block reads over it. Generic WebDAV input is not
supported.

### Library layout

- **FR-31:** Scan the configured ISO library recursively without following
  symbolic links or junctions. Project supported Xbox 360 ISOs into native
  `Content/0000000000000000/<TitleID>/00007000/` packages.
- **FR-32:** Expose every source without asking the user to choose. Where two
  sources produce the same package path, expose one by a fixed rule and report
  the other as excluded.
- **FR-33:** If the display title cannot be read, use the ISO filename and
  report a warning.
- **FR-34:** Keep source ISOs unchanged and retain persistent projection indexes.
- **FR-35:** Report excluded sources, duplicate packages and conflicts.
- **FR-36:** Do not expose extracted `Games/ISOs/` or `Games/Original/` views.
- **FR-37:** Detect original Xbox XDVDFS ISOs in the same library and project
  them with content type `00005000`, using metadata from `default.xbe`.
  Original Xbox GOD gameplay and launch compatibility remain unverified.
- **FR-38:** Scan the library directory for existing SVOD GOD
  packages and expose their unchanged headers and data files under the native
  `Content/0000000000000000/<TitleID>/<ContentType>/` layout. Report invalid,
  incomplete, and duplicate packages; support ISO and existing GOD sources.
  Import does not establish license validity or launch compatibility.
- **FR-39:** Support one mixed library root containing ISO, GOD, and standalone
  STFS packages such as arcade games, add-ons, and title updates. Preserve native
  package bytes and report invalid or duplicate content. The fixed USB capacity
  and console licensing and compatibility limitations still apply.

## 4. Connecting Pis and USB

- **FR-11:** The server indexes the library in the background and exposes all
  of it; it reports progress until the library is ready.
- **FR-12:** A Pi holding the server's key is connected automatically when the
  library is ready, and again whenever a connection ends. The user does not
  start, confirm or stop this.
- **FR-13:** One server serves any number of Pis. A Pi serves one server at a
  time and tells any other server holding the key that it is busy.
- **FR-14:** The Pi presents the drive only while its connection is up and
  takes it away when the connection ends, so the drive never shows a library
  the server no longer has.
- **FR-15:** The Pi keeps no state: no saved server and no record of a
  library. Server and Pi can be powered on in either order.
- **FR-16:** The Pi takes its network address from DHCP or from fixed settings
  (address, gateway, name servers) in the same file as its Wi-Fi settings.
- **FR-17:** The server's page lists each Pi with its state and last error.
  That state alone is not proof that the Xbox sees the drive.

See [setup](SETUP.md#connecting-pis) for operating details.

## 5. Disk capacity and identity

- **FR-18:** The experimental automatic GOD library uses 4096-byte
  sectors and advertises either 4 TiB minus one sector or, for a
  larger source, 16 TiB minus one sector. Filesystem overhead reduces usable
  capacity. Other logical sector sizes are not supported.
- **FR-19:** Smaller source disks are padded with zeroes. This does not enlarge
  their filesystem or usable free space. Oversized or non-sector-aligned
  sources are rejected rather than truncated. The library must fit
  the single volume.
- **FR-20:** USB identity should allow Aurora to retain its scan path.
- **FR-21:** The Aurora device ID should remain stable across Pi reboots and
  reconnections.
- **FR-22:** Identity behavior across library changes should be validated.

FR-20 through FR-22 are targets, not verified behavior. Existing scan paths may
need updating after the library changes.

## 6. Setup and security

- **FR-23:** The server generates and persists a random Pi communication key
  and a separate web UI password on first start. The authenticated library
  page generates downloadable Pi setup files containing the communication
  key and user-provided Wi-Fi settings. It also permits replacing the Pi key
  and configuring Pi addresses; changes apply immediately and are persisted.
- **FR-24:** The library page and manifest require the web UI password. The
  server prints it at startup; a Pi without the matching
  communication key accepts no server.
- **FR-25:** Server and Pi each prove they hold the key before any disk data
  flows, and neither accepts a peer that does not. The design is still for a
  trusted network: disk data is neither encrypted nor signed in transit, and
  plain HTTP does not protect the web UI sign-in or Wi-Fi setup download.
- **FR-26:** Transport protection for disk data remains to be decided.
- **FR-27:** Public images do not expose an interactive Pi login or Pi web UI.
  A separate private debug image may enable SSH.

Encryption of disk data and HTTPS provisioning remain to be specified.

## 7. Release and documentation

- **FR-28:** Publish source code on GitHub and provide downloadable Pi images
  and PC server builds.
- **FR-29:** Provide setup, operation, troubleshooting, and build instructions,
  checksums, and applicable third-party notices.
- **FR-30:** Validate releases with automated tests and hardware checks. A
  successful build alone does not establish hardware compatibility.

The [v0.5.0-alpha.1 prerelease](https://github.com/gytis-hv/X360-NetDrive/releases/tag/v0.5.0-alpha.1)
provides a public Pi image, server builds, and checksums, but predates the
GOD-only, 4K-only server. Hardware results and remaining compatibility limits
are described in [SETUP.md](SETUP.md).

## 8. Constraints and open decisions

- FAT32 limits individual files to less than 4 GiB. Virtual disk layout and
  resource limits need validation with the intended libraries.
- Source content should not be changed while the Xbox is using it until safe
  dynamic-update behavior is defined.
- Device identity and capacity behavior need further investigation and
  hardware testing.
- The project is licensed under MIT. Third-party components and Raspberry Pi OS
  retain their own licenses and distribution obligations.
- Published images and server builds do not change when repository files
  change; use artifacts and documentation from the same release.

Current build and setup instructions are in [BUILDING.md](BUILDING.md) and
[SETUP.md](SETUP.md); they describe the implementation as it exists, not
necessarily all targets in this document.
