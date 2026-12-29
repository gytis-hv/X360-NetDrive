import json
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.request
import urllib.error


def create_iso(path):
    image = bytearray(0x12000)
    signature = b"MICROSOFT*XBOX*MEDIA"
    image[0x10000:0x10000 + len(signature)] = signature
    image[0x107EC:0x107EC + len(signature)] = signature
    struct.pack_into("<II", image, 0x10014, 1, 128)
    xex = bytearray(64)
    xex[:4] = b"XEX2"
    struct.pack_into(">III", xex, 20, 1, 0x00040006, 40)
    struct.pack_into(">I", xex, 40, 0x12345678)
    struct.pack_into(">I", xex, 52, 0x87654321)
    xex[56:60] = bytes([0x57, 0xA3, 1, 1])
    entry = 2048
    struct.pack_into("<II", image, entry + 4, 3, len(xex))
    name = b"default.xex"
    image[entry + 13] = len(name)
    image[entry + 14:entry + 14 + len(name)] = name
    image[3 * 2048:3 * 2048 + len(xex)] = xex
    path.write_bytes(image)


def verify_unsupported_modes(executable, root):
    for option, value in (("--god", "true"), ("--god-only", "true"),
                          ("--selection-only", "true"), ("--iso-metadata-layout", "false"),
                          ("--auto-library", "true"), ("--auto-library", "false"),
                          ("--sector-bytes", "512"),
                          ("--sector-bytes", "4096")):
        result = subprocess.run(
            [str(executable), option, value], cwd=root,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=20,
        )
        if result.returncode == 0 or f"{option} is no longer supported" not in result.stdout:
            raise AssertionError(f"Unsupported option {option} was not rejected explicitly: {result.stdout}")
        if option == "--sector-bytes" and "4096-byte sectors" not in result.stdout:
            raise AssertionError(f"Sector option did not report fixed 4096-byte sectors: {result.stdout}")
    print("PASS: verify_unsupported_modes")


def verify_automatic_god(executable, root):
    expected_sector_bytes = 4096
    with (root / "server.log").open("w+", encoding="utf-8") as log:
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
        base = f"http://127.0.0.1:{port}"
        process = subprocess.Popen(
            [str(executable), "--iso", str(root / "smoke.iso"), "--cache", str(root / "cache"),
             "--urls", base],
            cwd=root, stdout=log, stderr=subprocess.STDOUT,
            env={**os.environ, "DOTNET_NOLOGO": "1"},
        )
        try:
            deadline = time.monotonic() + 60
            while True:
                if process.poll() is not None:
                    raise RuntimeError(f"Server exited before readiness: {process.returncode}")
                try:
                    with urllib.request.urlopen(base + "/health", timeout=2) as response:
                        health = json.load(response)
                    break
                except (OSError, TimeoutError):
                    if time.monotonic() >= deadline:
                        raise TimeoutError("Server did not become ready")
                    time.sleep(0.5)
            if health["status"] != "ready" or health["games"] != 1:
                raise AssertionError(f"Unexpected health response: {health}")
            with urllib.request.urlopen(base + "/", timeout=10) as response:
                manifest = json.load(response)
            if not manifest["readOnly"] or not manifest["godOnly"]:
                raise AssertionError(f"Server did not expose a read-only GOD-only disk: {manifest}")
            if manifest["sectorBytes"] != expected_sector_bytes:
                raise AssertionError(f"Unexpected sector size: {manifest['sectorBytes']}")
            if (len(manifest["disks"]) != 1
                    or manifest["disks"][0]["disk"] != manifest["disk"]
                    or manifest["disks"][0]["sectorBytes"] != expected_sector_bytes):
                raise AssertionError(f"Expected a single 4K disk export: {manifest}")
            if manifest["games"][0]["godPackage"] != "Content/0000000000000000/87654321/00007000/12345678":
                raise AssertionError(f"Unexpected GOD path: {manifest['games'][0]}")
            with urllib.request.urlopen(base + "/catalog", timeout=10) as response:
                catalog = json.load(response)
            if len(catalog["defaultGames"]) != 1:
                raise AssertionError(f"Automatic game was not selected by default: {catalog}")
            request = urllib.request.Request(
                base + "/selections", data=b'{"games":[]}', headers={"Content-Type": "application/json"})
            with urllib.request.urlopen(request, timeout=10) as response:
                selected = json.load(response)
            if not selected["godOnly"] or selected["sectorBytes"] != expected_sector_bytes:
                raise AssertionError(f"Unexpected selected disk: {selected}")
            if "webDav" in manifest:
                raise AssertionError("Manifest still advertises WebDAV")
            try:
                urllib.request.urlopen(base + "/webdav/", timeout=10)
            except urllib.error.HTTPError as error:
                if error.code != 404:
                    raise
            else:
                raise AssertionError("WebDAV endpoint is still available")

            def read_range(offset, length):
                request = urllib.request.Request(base + selected["disk"], headers={
                    "Range": f"bytes={offset}-{offset + length - 1}"})
                with urllib.request.urlopen(request, timeout=10) as response:
                    data = response.read()
                    if response.status != 206 or len(data) != length:
                        raise AssertionError("Invalid disk range response")
                    return data

            mbr = read_range(0, 512)
            if mbr[510:512] != b"\x55\xaa":
                raise AssertionError("Invalid MBR signature")
            partition = struct.unpack_from("<I", mbr, 454)[0] * expected_sector_bytes
            boot = read_range(partition, 512)
            sector_size = struct.unpack_from("<H", boot, 11)[0]
            if sector_size != expected_sector_bytes:
                raise AssertionError(f"Unexpected FAT sector size: {sector_size}")
            cluster_size = sector_size * boot[13]
            reserved = struct.unpack_from("<H", boot, 14)[0]
            fat_size = struct.unpack_from("<I", boot, 36)[0]
            data_start = partition + (reserved + boot[16] * fat_size) * sector_size
            cluster = struct.unpack_from("<I", boot, 44)[0]
            for alias in (b"CONTENT    ", b"000000~1   ", b"87654321   ", b"00007000   ", b"12345678   "):
                directory = read_range(data_start + (cluster - 2) * cluster_size, cluster_size)
                if cluster == struct.unpack_from("<I", boot, 44)[0] and b"GAMES      " in directory:
                    raise AssertionError("Extracted Games directory is present in the automatic export")
                entries = (directory[i:i + 32] for i in range(0, len(directory), 32))
                entry = next((item for item in entries if item[:11] == alias), None)
                if entry is None:
                    raise AssertionError(f"Missing FAT entry {alias!r}")
                cluster = (struct.unpack_from("<H", entry, 20)[0] << 16) | struct.unpack_from("<H", entry, 26)[0]
            if read_range(data_start + (cluster - 2) * cluster_size, 4) != b"LIVE":
                raise AssertionError("Generated GOD header was not readable")
            entries = (directory[i:i + 32] for i in range(0, len(directory), 32))
            data_entry = next((item for item in entries if item[:11] == b"123456~1DAT"), None)
            if data_entry is None:
                raise AssertionError("Missing GOD data directory")
            data_cluster = ((struct.unpack_from("<H", data_entry, 20)[0] << 16)
                            | struct.unpack_from("<H", data_entry, 26)[0])
            data_directory = read_range(data_start + (data_cluster - 2) * cluster_size, cluster_size)
            entries = (data_directory[i:i + 32] for i in range(0, len(data_directory), 32))
            part = next((item for item in entries if item[:11] == b"DATA0000   "), None)
            if part is None:
                raise AssertionError("Missing GOD data part")
            part_cluster = (struct.unpack_from("<H", part, 20)[0] << 16) | struct.unpack_from("<H", part, 26)[0]
            expected_xex = (root / "smoke.iso").read_bytes()[3 * 2048:3 * 2048 + 64]
            if read_range(data_start + (part_cluster - 2) * cluster_size + 0x2000 + 3 * 2048, 64) != expected_xex:
                raise AssertionError("Generated GOD data did not contain the source executable")
            print(f"PASS: verify_automatic_god ({expected_sector_bytes}-byte sectors)")
        except Exception:
            log.flush()
            log.seek(0)
            print(log.read(), file=sys.stderr)
            raise
        finally:
            process.terminate()
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()


def main():
    executable = Path(sys.argv[1]).resolve(strict=True)
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        isolated = root / executable.name
        shutil.copy2(executable, isolated)
        isolated.chmod(isolated.stat().st_mode | 0o111)
        for dependency in executable.parent.iterdir():
            if dependency.is_file() and dependency.suffix.lower() in (".dll", ".json", ".deps"):
                shutil.copy2(dependency, root / dependency.name)
        create_iso(root / "smoke.iso")
        verify_unsupported_modes(isolated, root)
        verify_automatic_god(isolated, root)


if __name__ == "__main__":
    main()
