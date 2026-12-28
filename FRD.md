# X360-NetDrive functional requirements

Status: draft for review. These requirements describe the intended product;
they are not a claim that every feature has been implemented or verified.

## 1. Purpose and scope

X360-NetDrive lets an Xbox 360 access network-hosted content through a
Raspberry Pi presenting a USB storage device. The product includes a Pi image,
a browser-based control page, and a required **X360 Net Server**.
Source code and built releases are to be available on GitHub.

## 2. Supported environment

- **FR-01:** The bridge targets a Raspberry Pi Zero 2 W connected to an
  Xbox 360 by USB and to the network by Wi-Fi.
- **FR-02:** The bridge presents one read-only USB volume from the selected
  server and game selection.
- **FR-03:** The Xbox chooses the drive name, such as `USB0:`. X360-NetDrive
  does not guarantee that name.
- **FR-04:** The bridge does not bypass Xbox content restrictions or sign or
  license game content. Baseline file access on unmodified Xbox 360 consoles
  is a target and must not require Xbox-side patches; visibility and game
  launch compatibility are not guaranteed.

## 3. Content sources

- **FR-05:** The Pi connects only to X360 Net Server using the project's
  server-to-Pi protocol. Generic WebDAV sources are out of scope.
- **FR-06:** The server discovers the Pi or uses a configured Pi address and
  supplies its own reachable base URL with a game selection.
- **FR-07:** The Pi requests a snapshot for that selection and presents it as
  a single USB drive.
- **FR-08:** X360 Net Server scans a directory of ISO files, constructs the
  virtual FAT disk layout, and serves disk data on demand without creating
  a full extracted copy or disk image.
- **FR-09:** X360 Net Server reports excluded ISOs and warnings. For now, changes to
  the ISO library require restarting the server and reconnecting the Pi.
  Dynamic updates are a future requirement; their behavior and safety while
  the drive is in use remain to be defined.
- **FR-10:** ISO contents are presented as files, not as an emulated physical
  disc. GOD/SVOD projection is experimental.

The existing HTTP manifest and range-addressed disk endpoint provide the
current implementation of the server-to-Pi protocol. Generic WebDAV input
is no longer supported by the current repository code.

### X360 Net Server ISO folder layout

These are the current server's layout rules, included for review as product
requirements.

- **FR-31:** Scan the configured ISO library recursively, without following
  symbolic links or junctions. Expose each supported Xbox 360 ISO's contents in its own
  folder under `Games/ISOs/`.
- **FR-32:** By default, name the folder using the embedded display title and
  available metadata, in this order:
  `Title [TitleID][Disc N of M][MediaID]`. IDs use eight uppercase hexadecimal
  digits. Omit unavailable IDs; omit the disc group when its number or count is
  unavailable or both are 1. Do not emit empty brackets.
- **FR-33:** If the display title cannot be read, use the ISO filename without
  its extension and report a warning. A user-specified title can override the
  display title in single-ISO mode.
- **FR-34:** Normalize folder titles for FAT compatibility: replace invalid
  characters with underscores, limit the title component to 160 UTF-16 code
  units without splitting a character, trim leading and trailing whitespace
  and trailing periods, and use `Untitled` if nothing remains. Report a warning
  when the title changes; do not modify the source ISO.
- **FR-35:** Resolve folder-name collisions case-insensitively without merging
  games. When a collision is found, number the first folder `(1)` and subsequent
  folders `(2)`, `(3)`, and so on, and report a warning. Rebuilding an unchanged
  library should produce the same paths; adding or removing a collision may
  change existing paths.
- **FR-36:** Offer the existing optional source-relative layout under `Games/`
  for Xbox 360 ISOs instead of the default metadata-based layout.

For example, `Games/ISOs/Example [12345678][Disc 1 of 2][ABCDEF01]/`
contains that ISO's projected files, including its `default.xex` when present.
The server presents the tree through the virtual FAT disk.

- **FR-37:** Detect original Xbox XDVDFS ISOs in the same configured library
  and expose their files under `Games/Original/`, using the title and title ID
  from `default.xbe` where available. Experimental GOD projection also supports
  these images using content type `00005000`; original Xbox GOD gameplay
  and launch compatibility remain unverified.
- **FR-38:** Optionally scan a separate directory for existing SVOD GOD
  packages and expose their unchanged headers and data files under the native
  `Content/0000000000000000/<TitleID>/<ContentType>/` layout. Report invalid,
  incomplete, and duplicate packages; support GOD-only and mixed libraries.
  Import does not establish license validity or launch compatibility.
- **FR-39:** Support one mixed library root containing ISO, GOD, and standalone
  STFS packages such as arcade games, add-ons, and title updates. Preserve native
  package bytes and report invalid or duplicate content. The fixed USB capacity
  and console licensing and compatibility limitations still apply.

## 4. Server selection and USB control

- **FR-11:** The server indexes the library and offers selectable games.
- **FR-12:** Users can mount a selection, replacing the currently mounted
  source. Matching content is included by title ID when available.
- **FR-13:** Users can unmount a source while retaining the server's selection.
- **FR-14:** Users can reconnect the saved selection from the server page.
- **FR-15:** Before a switch or detach, the page requires confirmation that
  the Xbox has stopped using the drive.
- **FR-16:** The selected source and game IDs persist across Pi reboots and
  are used to recreate the selected snapshot at startup.
- **FR-17:** The page displays source and USB service status and errors.
  Service status alone is not proof that the Xbox sees the drive.

FR-13 and FR-14 remain targets rather than dedicated UI actions. In normal
selection mode, successfully applying an empty selection disconnects USB and
clears both the Pi's saved selection and the server's saved game selection.
Applying games again reconnects it. In automatic-library mode an empty choice
list instead applies automatic defaults; the current page has no disconnect
button. See [setup](SETUP.md#server-controlled-selection) for operating details.

## 5. Disk capacity and identity

- **FR-18:** Normal selection uses 512-byte logical sectors and advertises
  2 TiB minus one sector. Experimental automatic GOD selection defaults to
  4096-byte sectors and advertises either 4 TiB minus one sector or, for a
  larger source, 16 TiB minus one sector. Filesystem overhead reduces usable
  capacity; a 512-byte fallback is available.
- **FR-19:** Smaller source disks are padded with zeroes. This does not enlarge
  their filesystem or usable free space. Oversized or non-sector-aligned
  sources are rejected rather than truncated. Each selected snapshot must fit
  the single volume.
- **FR-20:** USB identity should allow Aurora to retain its scan path.
- **FR-21:** The Aurora device ID should remain stable across Pi reboots and
  reconnections.
- **FR-22:** Identity behavior across selection switches should be validated.

FR-20 through FR-22 are targets, not verified behavior. Existing scan paths may
need updating after switching selections.

## 6. Setup and security

- **FR-23:** Users configure Wi-Fi and a unique shared control token on the SD
  card and server before use.
- **FR-24:** The control page requires sign-in. The public image does not
  include a shared default token.
- **FR-25:** The current design is for a trusted network. Plain HTTP does not
  encrypt control-page credentials or traffic.
- **FR-26:** The previous requirement for authenticated WebDAV sources is
  superseded. Authentication and transport protection for X360 Net Server
  remain to be decided.
- **FR-27:** Public images do not expose an interactive Pi login or Pi web UI.
  A separate private debug image may enable SSH.

Server data authentication and HTTPS provisioning remain to be specified.

## 7. Release and documentation

- **FR-28:** Publish source code on GitHub and provide downloadable Pi images
  and PC server builds.
- **FR-29:** Provide setup, operation, troubleshooting, and build instructions,
  checksums, and applicable third-party notices.
- **FR-30:** Validate releases with automated tests and hardware checks. A
  successful build alone does not establish hardware compatibility.

The [v0.5.0-alpha.1 prerelease](https://github.com/gytis-hv/X360-NetDrive/releases/tag/v0.5.0-alpha.1)
provides a public Pi image, server builds, and checksums. Hardware results and
remaining compatibility limits are described in [SETUP.md](SETUP.md).

## 8. Constraints and open decisions

- FAT32 limits individual files to less than 4 GiB. Virtual disk layout and
  resource limits need validation with the intended libraries.
- Source content should not be changed while the Xbox is using it until safe
  dynamic-update behavior is defined.
- Device identity and capacity behavior need further investigation and
  hardware testing.
- The project license is undecided.
- Published images and server builds do not change when repository files
  change; use artifacts and documentation from the same release.

Current build and setup instructions are in [BUILDING.md](BUILDING.md) and
[SETUP.md](SETUP.md); they describe the implementation as it exists, not
necessarily all targets in this document.
