# Building and testing

Commands start at the repository root unless stated otherwise. The PC server
and Raspberry Pi image are independent builds.

## .NET server

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
The first build restores NuGet packages and needs access to the configured
package sources.

From PowerShell:

```powershell
dotnet build .\server\X360-NetDrive.slnx --configuration Release
dotnet test .\server\X360-NetDrive.slnx --configuration Release --no-build
dotnet publish .\server\src\X360NetDrive.Server --configuration Release
```

The framework-dependent publish is in
`server/src/X360NetDrive.Server/bin/Release/net10.0/publish/`. It requires the
matching .NET 10 ASP.NET Core runtime on the host. Keep the published files
together, including `LICENSE` and `THIRD_PARTY_NOTICES.md`. For running it, see
[server setup](SETUP.md#1-prepare-the-content-host).

### Timing a scan

`--scan-only` scans the library, prints what it found and exits without
starting the server. With `--scan-timings` it also prints, for each scan, the
time of every phase together with the file opens, reads and megabytes each phase
asked of the library, how many ISOs came from the cache, how much was hashed and
at what rate, and the slowest ISOs. A run that reads terabytes need not be
repeated to learn something: these options narrow or change what is scanned, and
none of them alters what a normal scan exposes.

On a terminal the scan is shown live: images and bytes done, the rate at which
images without a saved hash index are being read, an estimate of the time left,
the phase that is running, each image being opened, queued or hashed, and the
latest log messages. When it ends, tables give the phases, what was excluded or
drew a warning, and (with `--scan-timings`) the slowest ISOs. When output is
redirected, or with `--scan-plain`, nothing is drawn: log lines and plain-text
reports are written as before, plus a progress line every 15 seconds. While a
server indexes, `/health` and the library page give the same bytes, rate and
estimate. The estimate assumes that the images not yet reached need hashing as
often as those reached so far did.

| Option | Use |
| --- | --- |
| `--scan-workers <1-64>` | Maximum concurrent ISO indexing and loose-content inspection operations (default 8). Also applies to the server. |
| `--scan-filter <text>` | Only ISOs whose path under the library root contains the text, ignoring case. |
| `--scan-skip-isos <n>` | Leave out the first *n* ISOs of the sorted list (after the filter), to reach images the operating system has not cached. |
| `--scan-max-isos <n>` | Stop after *n* ISOs. These three options prevent cleanup of unused cache entries, but the scan can still create or update entries. |
| `--scan-repeat <n>` | Scan *n* times in one process and print the runs side by side: the first fills the caches, the rest show what a restart costs. |
| `--scan-no-hash` | Build no hash indexes: an image without a saved index gets a placeholder, so every other phase of a library-sized scan can be timed without reading its terabytes. A saved index is still used. Never serve a library opened this way. |
| `--scan-no-god` | Leave out GOD packages and loose content, to time the ISOs alone. |
| `--scan-fresh-cache` | Use an empty temporary cache, removed afterwards, so a cold scan can be repeated. Cannot be combined with `--cache`. |
| `--scan-hash-workers <1-16>` | Hash indexes built at the same time on each physical disk (default 1: one image is read sequentially). Images on different disks (see `--library-root` more than once) are always hashed at the same time. More per disk may help on solid-state or network storage. Applies to the server as well. |
| `--scan-single-hash-gate` | Hash one image at a time across all disks, as before a gate per disk existed, to measure what hashing several disks at once gains. |
| `--scan-cached-reads` | Read images through the operating system's file cache to hash them. By default (Windows) they are read in 8 MiB steps without it: as fast on a disk, and a library of terabytes no longer pushes everything else out of the cache. Applies to the server as well. |
| `--scan-report <file>` | Write every run's phases and per-ISO timings to a JSON file. |
| `--scan-plain` | Plain text and log lines even on a terminal, for copying a run into a bug report. |
| `--scan-trace-reads <file>` | Write each read of under 1 MiB (when, how long, offset, length, file) to tab-separated text, to see how many seeks a phase costs. |

For example, to time everything except hashing on a whole library, cold and then
warm, and to time the hashing of a single image:

```powershell
$server = .\server\src\X360NetDrive.Server\bin\Release\net10.0\X360NetDrive.Server.exe
& $server --scan-only --library-root G:\Xbox\Games --scan-fresh-cache --scan-no-hash --scan-repeat 2 --scan-timings
& $server --scan-only --library-root G:\Xbox\Games --scan-fresh-cache --scan-no-god --scan-filter "Bayonetta" --scan-timings
```

The operating system caches what it reads, so a second look at the same ISOs
measures memory, not the disk: take the cold figure from images the machine has
not read lately.

What the hashing options gained when measured (a six-core desktop; 4 synthetic 1.5 GB images per disk,
cold, `--scan-fresh-cache`):

- Two spinning disks (`--library-root` twice): 52 s with a gate per disk, 72-78 s with `--scan-single-hash-gate`. The
  slower disk sets the time; the library on one disk gains nothing.
- One NVMe disk: 10.1 s with one hash worker (610 MB/s), 8.4-8.6 s with two, 7.0-8.4 s with four. Hashing already
  uses every core, so more workers only fill the gaps between reads; the default of one stays right for a spinning disk.
- Reading without the file cache matched reading through it when the data came off the disk (580-630 MB/s against
  540-555 MB/s on the NVMe disk; 84 against 85 MB/s on a USB disk). Only data already in memory is faster cached
  (980 MB/s), which a first scan of a library larger than memory never has.

For ISO metadata indexing, a separate comparison on a USB game library used an
empty application cache for each run, but a warm operating-system cache. With
hashing and GOD scanning disabled, 8 workers took 7.73-8.29 s, 4 took
9.29-9.31 s, and 16 took 8.03-8.11 s. Eight remains the default: this
comparison does not measure a cold disk or full production scan.

### Self-contained single-file server

For example, build the Windows x64 executable from PowerShell:

```powershell
dotnet publish .\server\src\X360NetDrive.Server\X360NetDrive.Server.csproj `
  --configuration Release --runtime win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none -p:DebugSymbols=false --output .\publish\win-x64
```

Use `linux-x64` for Linux x64. These are self-contained: the host does not need
a separate .NET runtime. Linux still requires compatible system libraries,
including ICU and OpenSSL. The executable may extract native runtime files to a
temporary location at startup. Keep `LICENSE` and `THIRD_PARTY_NOTICES.md`
with the executable when distributing it. The release workflow packages the
executable, project license, and third-party notices; see
[GitHub releases](#github-releases).

Run the release smoke checks on a freshly published executable for the current
host (the example uses Windows). The harness copies only the executable into a
temporary directory and starts it locally with a synthetic ISO; it needs the
.NET 10 SDK but no Python, real games, or devices.

```powershell
dotnet run --project .\server\tests\X360NetDrive.Server.Smoke --configuration Release -- .\publish\win-x64\X360NetDrive.Server.exe
```

The harness plays the Pi: it listens, and the server must connect to it and
prove it holds the Pi link key. The checks cover refusal of bad command lines,
the one-line report of an address that is already in use, distinct Pi and web
UI keys, authenticated manifest and library page access, a Pi setup ZIP
download, and reads of the 4K FAT filesystem and generated GOD payload over
that connection.

## Raspberry Pi image

### Prerequisites

Use a Debian/Ubuntu Linux build host with root access, internet access, enough
free disk space for the downloaded archive and expanded image, loop devices,
mounts, and `systemd-nspawn`. Cross-architecture builds need working ARM user
emulation/binfmt support. WSL2 requires these features to be available in its
environment; they are not guaranteed in every WSL configuration.

The builder needs Go 1.24 or newer on the host to cross-compile the Pi agent
(no Go runtime is needed on the Pi), plus these packages:

```bash
sudo apt update
sudo apt install wget xz-utils parted e2fsprogs qemu-user-binfmt systemd-container
```

It downloads the 2024-11-19 Raspberry Pi OS Lite ARMHF image, verifies its
SHA-256, and installs additional packages inside it. Installed package versions
are not pinned, so builds are not reproducible.

### Public image

Run from the `rpi` directory so the builder finds its assets:

```bash
cd rpi
sudo env GO="$(command -v go)" bash build_image.sh
```

The public build removes the base image's first-boot `pi` placeholder account
and rejects unexpected interactive accounts. It locks root and masks
first-boot account creation, SSH and console getty services. It does not accept
an account file. Configure Wi-Fi and the Pi link key by downloading setup files
from the authenticated server page; adjust the address on `bootfs` if using a
fixed IP. See [Prepare and use](SETUP.md). The image includes the project's MIT
license beside the agent.

The builder caches the base archive in `rpi/build_work/` and writes the raw
`rpi/x360-netdrive-v1.0.img`. A cached archive that fails checksum verification
must be removed and downloaded again. **The output image is overwritten by the
next build.** Back it up first if needed. The builder uses `/mnt/x360_rpi_img`:
do not run concurrent builds or use that mount point for anything else.
The image build needs root and can modify loop devices and mounts; run it only
on a suitable isolated build host.

### Private debug image

For SSH access and periodic diagnostic snapshots, create a private debug image.
It provisions an account; **never publish a debug image or its account file**.
Create a file outside the repository containing exactly one line:

```text
netdrive:<SHA-512-crypt-password-hash>
```

Replace the placeholder with the output of `openssl passwd -6`, which prompts
for a password. Use a non-root username beginning with a lowercase letter,
followed by lowercase letters, digits, or hyphens, at most 32 characters. Keep
the file private (`chmod 600 /path/to/userconf.txt`) and do not commit it.
Do not use a plaintext password.

For example, on the build host, create a private directory and file; substitute
your own username and keep the directory and its contents private:

```bash
mkdir -p "$HOME/x360-private"
chmod 700 "$HOME/x360-private"
umask 077
printf 'netdrive:' > "$HOME/x360-private/userconf.txt"
openssl passwd -6 >> "$HOME/x360-private/userconf.txt"
```

Enter and confirm the password at the prompts. Check that the file contains
one `username:hash` line, without sharing it.

Build from `rpi/`:

```bash
cd rpi
sudo env HEADLESS_DEBUG=1 GO="$(command -v go)" bash build_image.sh /path/to/userconf.txt
```

For the example above, supply the absolute path to the file in
`$HOME/x360-private/`; the `userconf.txt` path must remain accessible to root.
With no argument, the debug build reads `config/userconf.txt` relative to `rpi/`.
The account is provisioned before the overlay is enabled and the image's copy
of `userconf.txt` is consumed. The debug build overwrites the same output filename
as the public build. Use debug images only on a trusted network.

## Test Pi scripts and agent

On Linux or WSL, from the repository root:

```bash
(cd rpi/agent && go test ./...)
for script in rpi/build_image.sh rpi/scripts/*.sh; do
    bash -n "$script" || exit
done
```

The Go tests include Linux shell-script checks, which are skipped on Windows.
They cover the key handshake, discovery and the Wi-Fi script, with stand-ins
for the block device and the USB gadget; neither is touched.
These checks do not build, flash, or modify an image. A successful build or
test run alone does not establish hardware or release readiness.

Build the Pi agent from `rpi/agent/`:

```bash
CGO_ENABLED=0 GOOS=linux GOARCH=arm GOARM=7 go build -trimpath -ldflags="-s -w" -o x360-netdrive-agent .
```

The image builder does this cross-compilation automatically and installs the
executable with its systemd unit. No npm packages or frontend build are needed.

### Checking the agent against a real block device

No automated test covers the part of the agent that drives the kernel
(`nbd_linux.go`). It can be exercised without a Pi on any Linux machine or WSL
distribution that has the `nbd` kernel module and root access:

1. Build the agent for that machine (`CGO_ENABLED=0 go build -o agent .` in
   `rpi/agent/`) and load the module with `sudo modprobe nbd`.
2. The USB gadget needs Pi hardware, so put a script named `modprobe` that
   only exits 0 in a directory of its own, and write any serial number and a
   key to two files.
3. Run the agent as root with that directory first in `PATH`:
   `./agent --key-file key.txt --serial-file serial.txt --device /dev/nbd0`.
4. Start the server, sign in to its page, and enter the key from `key.txt` and
   the machine's address in **Pi connection settings**.

`/dev/nbd0` should then report 4,398,046,507,008 bytes, 4096-byte sectors and
read-only (`blockdev --getsize64 --getss --getro /dev/nbd0`), and its first
partition mounts read-only as FAT32. Stopping the server should return the
device to size 0, and starting it again should bring the drive back. This
checks the handshake and the block path; it does not check the USB gadget, the
Pi's kernel or the Xbox.

## GitHub releases

Every branch push and pull request runs the
[checks workflow](.github/workflows/ci.yml): the server tests, a syntax check of
the Pi scripts, and `go vet` and the Pi agent's tests with the race detector.

Pushing a `v*` tag runs the [release workflow](.github/workflows/release.yml),
which runs the same checks first.
After tests pass, it builds the public no-login Pi image and single-file server
executables for Windows x64 and Linux x64. Each server executable is smoke-tested
in isolation. If all jobs succeed, the workflow creates a GitHub release or
uploads to the existing release for the tag, replacing same-named assets. Tags
containing a hyphen, such as `v0.5.0-alpha.1`, are published as prereleases
when the workflow creates the release. An existing release keeps its draft and
prerelease settings; uploading assets does not publish an existing draft.
The downloads are:

- `x360-netdrive-rpi-zero2w.img.xz` — compressed raw SD-card image.
- `x360-netdrive-server-win-x64.zip` and `x360-netdrive-server-linux-x64.zip`
  — executable, project MIT license, and server third-party notices.
- `SHA256SUMS.txt` — SHA-256 checksums of those three downloads.

Verify the checksums after download as described in
[Prepare and use](SETUP.md#2-flash-the-pi-image). For the image, decompress the
`.xz` to obtain the `.img` before flashing, or use an imager that supports `.xz`.
Use an unmodified trusted image and check
[setup instructions](SETUP.md#2-flash-the-pi-image).
The workflow does not publish private debug images. A successful workflow is
not a substitute for testing the image on hardware or reviewing third-party
license obligations, including Raspberry Pi OS package obligations.

Release assets and documentation linked to a release tag are snapshots of that
tag. Later changes on the default branch do not update the published image,
server binaries, or tagged documentation. Publish a new version to distribute
later changes.
