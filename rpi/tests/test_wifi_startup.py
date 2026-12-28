import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "scripts" / "x360-netdrive.sh"
USB_DISK_BYTES_4K = 4398046507008
MAX_DISK_BYTES_4K = 17592186040320


def shell_path(path):
    value = str(path)
    if os.name == "nt":
        drive, rest = os.path.splitdrive(value)
        return "/" + drive[0].lower() + rest.replace("\\", "/")
    return value


class WifiStartupTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.config = self.root / "config.txt"
        self.calls = self.root / "calls.txt"
        self.calls.touch()
        stub = self.root / "stub"
        stub.write_text(
            """#!/bin/bash
set -eu
command=${0##*/}
printf '%s\\n' "$command $*" >> "$CALLS"
if [ "$command" = nmcli ] && [ "${1:-}" = -g ]; then
    echo X360NetWiFi
elif [ "$command" = nmcli ] && [ "${1:-}" = --wait ] && [ "${FAIL_WIFI:-0}" = 1 ]; then
    echo 'Wi-Fi association failed' >&2
    exit 10
elif [ "$command" = nbd-client ]; then
    exit "${NBD_CLIENT_STATUS:-0}"
elif [ "$command" = nbd-size ]; then
    printf '%s\\n' "${NBD_SOURCE_BYTES:-8192}"
    exit "${NBD_SIZE_STATUS:-0}"
fi
"""
        )
        stub.chmod(0o755)
        for name in (
            "raspi-config", "rfkill", "nmcli", "ip", "curl", "modprobe",
            "nbdkit", "nbd-client", "nbd-size", "sleep",
        ):
            shutil.copyfile(stub, self.root / name)
            (self.root / name).chmod(0o755)
        self.bash = "bash"
        shell_path_env = f"{shell_path(self.root)}:{os.environ['PATH']}"
        if os.name == "nt":
            git = Path(shutil.which("git")).resolve()
            self.bash = str(git.parent.parent / "bin" / "bash.exe")
            shell_path_env = f"{shell_path(self.root)}:/usr/bin:/bin"
        self.env = dict(
            os.environ,
            PATH=shell_path_env,
            CONFIG_FILE=shell_path(self.config),
            CALLS=shell_path(self.calls),
            NBD_SIZE_HELPER=shell_path(self.root / "nbd-size"),
            STATE_DIR=shell_path(self.root / "state"),
            MOCK_PATH=shell_path(self.root),
        )
        self.config.write_bytes(
            b'WIFI_SSID="Test Network"\r\nWIFI_PASSWORD="test-only-secret"\r\n'
            b'WIFI_COUNTRY="US"\r\n'
        )

    def run_action(self, action):
        return subprocess.run(
            [self.bash, "-c", 'export PATH="$MOCK_PATH:$PATH"; source "$1" "$2"',
             "_", shell_path(SCRIPT), action], env=self.env,
            capture_output=True, text=True, timeout=10,
        )

    def source(self, url, sector_bytes=512):
        state = self.root / "state"
        state.mkdir(exist_ok=True)
        config = f"DISK_URL='{url}'\n"
        if sector_bytes == 4096:
            config += "SECTOR_BYTES=4096\n"
        (state / "source.conf").write_text(config)
        return state

    def test_wifi_connects_without_loading_usb(self):
        result = self.run_action("--wifi-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = self.calls.read_text().splitlines()
        self.assertIn(
            "nmcli --wait 30 device wifi connect Test Network password test-only-secret name X360NetWiFi",
            calls,
        )
        self.assertIn("ip -br address", calls)
        self.assertFalse(any(line.startswith(("curl ", "modprobe ")) for line in calls))
        self.assertNotIn("test-only-secret", result.stdout + result.stderr)

    def test_wifi_association_failure_is_reported_without_success_message(self):
        self.env["FAIL_WIFI"] = "1"
        result = self.run_action("--wifi-only")
        self.assertEqual(result.returncode, 10)
        self.assertIn("Wi-Fi association failed", result.stderr)
        self.assertNotIn("Wi-Fi connected.", result.stdout)
        self.assertNotIn("ip -br address", self.calls.read_text())

    def test_missing_wifi_settings_fail_before_network_changes(self):
        self.config.write_text('WIFI_SSID="Your_WiFi_Name"\n')
        result = self.run_action("--wifi-only")
        self.assertEqual(result.returncode, 1)
        self.assertIn("Configure WIFI_SSID", result.stderr)
        self.assertEqual(self.calls.read_text(), "")

    def test_empty_selection_does_not_connect_a_device(self):
        state = self.source("")
        result = self.run_action("--source-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse((state / "devices").exists())
        self.assertFalse(any(line.startswith(("curl ", "nbdkit ", "nbd-client ", "modprobe "))
                             for line in self.calls.read_text().splitlines()))

    def test_selected_disk_is_size_checked_before_one_read_only_source(self):
        state = self.source("http://server.test/exports/id/disk")
        result = self.run_action("--source-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = self.calls.read_text().splitlines()
        raw = shell_path(state / "nbd1-raw.sock")
        padded_socket = shell_path(state / "nbd1.sock")
        self.assertIn(f"nbdkit -r -U {raw} curl http://server.test/exports/id/disk "
                      "protocols=http,https timeout=30 tcp-keepalive=true tcp-nodelay=true", calls)
        size = next(line for line in calls if line.startswith("nbd-size "))
        self.assertIn(raw, size)
        self.assertIn("2199023255040", size)
        self.assertIn("--sector-bytes 512", size)
        padded = f"nbdkit --filter=truncate -U {padded_socket} nbd socket={raw} truncate=2199023255040"
        self.assertLess(calls.index(size), calls.index(padded))
        self.assertLess(calls.index(padded), calls.index(f"nbd-client -unix {padded_socket} /dev/nbd0 -b 512"))
        self.assertEqual((state / "devices").read_text(), "/dev/nbd0\n")
        self.assertFalse(any("g_mass_storage" in line for line in calls))

    def test_four_kibibyte_source_uses_sector_capacity_and_nbd_block_size(self):
        state = self.source("http://server.test/exports/id/disk", sector_bytes=4096)
        self.env["NBD_SOURCE_BYTES"] = str(USB_DISK_BYTES_4K)
        result = self.run_action("--source-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = self.calls.read_text().splitlines()
        raw = shell_path(state / "nbd1-raw.sock")
        padded_socket = shell_path(state / "nbd1.sock")
        size = next(line for line in calls if line.startswith("nbd-size "))
        self.assertIn(raw, size)
        self.assertIn(str(MAX_DISK_BYTES_4K), size)
        self.assertIn("--sector-bytes 4096", size)
        padded = (
            f"nbdkit --filter=truncate -U {padded_socket} nbd socket={raw} "
            f"truncate={USB_DISK_BYTES_4K}"
        )
        self.assertIn(size, calls)
        self.assertIn(padded, calls)
        self.assertLess(calls.index(size), calls.index(padded))
        self.assertLess(
            calls.index(padded),
            calls.index(f"nbd-client -unix {padded_socket} /dev/nbd0 -b 4096"),
        )
        self.assertNotIn(f"nbd-client -unix {padded_socket} /dev/nbd0 -b 512", calls)

    def test_four_kibibyte_source_above_four_tib_uses_expanded_padding(self):
        state = self.source("http://server.test/exports/id/disk", sector_bytes=4096)
        self.env["NBD_SOURCE_BYTES"] = str(USB_DISK_BYTES_4K + 4096)
        result = self.run_action("--source-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = self.calls.read_text().splitlines()
        raw = shell_path(state / "nbd1-raw.sock")
        padded_socket = shell_path(state / "nbd1.sock")
        size = next(line for line in calls if line.startswith("nbd-size "))
        padded = (
            f"nbdkit --filter=truncate -U {padded_socket} nbd socket={raw} "
            f"truncate={MAX_DISK_BYTES_4K}"
        )

        self.assertIn(str(MAX_DISK_BYTES_4K), size)
        self.assertIn("--sector-bytes 4096", size)
        self.assertLess(calls.index(size), calls.index(padded))
        self.assertLess(
            calls.index(padded),
            calls.index(f"nbd-client -unix {padded_socket} /dev/nbd0 -b 4096"),
        )

    def test_unknown_sector_geometry_fails_before_network_or_nbd_changes(self):
        state = self.source("http://server.test/exports/id/disk")
        (state / "source.conf").write_text(
            "DISK_URL='http://server.test/exports/id/disk'\nSECTOR_BYTES=1024\n"
        )
        result = self.run_action("--source-only")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Unsupported logical sector size: 1024", result.stderr)
        calls = self.calls.read_text().splitlines()
        self.assertFalse(any(line.startswith(("curl ", "nbdkit ", "nbd-client ", "modprobe "))
                             for line in calls))
        self.assertFalse((state / "devices").exists())

    def test_size_check_failure_prevents_padding_and_usb_connection(self):
        self.source("http://server.test/exports/id/disk")
        self.env["NBD_SIZE_STATUS"] = "42"
        result = self.run_action("--source-only")
        self.assertEqual(result.returncode, 42)
        calls = self.calls.read_text().splitlines()
        self.assertFalse(any("filter=truncate" in line or line.startswith("nbd-client ") for line in calls))

    def test_usb_attach_requires_single_source_and_is_read_only(self):
        result = self.run_action("--usb-attach")
        self.assertNotEqual(result.returncode, 0)
        state = self.source("http://server.test/exports/id/disk")
        (state / "devices").write_text("/dev/nbd0\n/dev/nbd1\n")
        result = self.run_action("--usb-attach")
        self.assertNotEqual(result.returncode, 0)
        (state / "devices").write_text("/dev/nbd0\n")
        serial = self.root / "serial"
        serial.write_bytes(b"test-serial\0")
        self.env["USB_SERIAL_FILE"] = shell_path(serial)
        result = self.run_action("--usb-attach")
        self.assertEqual(result.returncode, 0, result.stderr)
        gadget = next(line for line in self.calls.read_text().splitlines() if line.startswith("modprobe g_mass_storage "))
        self.assertIn("file=/dev/nbd0 ", gadget)
        self.assertIn("ro=1 ", gadget)
        self.assertIn("removable=1 ", gadget)
        self.assertIn("iSerialNumber=test-serial", gadget)

    def test_disconnect_surfaces_device_check_failure_and_keeps_state(self):
        state = self.source("http://server.test/exports/id/disk")
        (state / "devices").write_text("/dev/nbd0\n")
        self.env["NBD_CLIENT_STATUS"] = "42"
        result = self.run_action("--disconnect")
        self.assertEqual(result.returncode, 42, result.stderr)
        self.assertIn("Cannot check NBD connection", result.stderr)
        self.assertTrue((state / "devices").exists())

    def test_disconnect_releases_the_single_device(self):
        state = self.source("http://server.test/exports/id/disk")
        (state / "devices").write_text("/dev/nbd0\n")
        result = self.run_action("--disconnect")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("nbd-client -d /dev/nbd0", self.calls.read_text().splitlines())
        self.assertFalse((state / "devices").exists())


if __name__ == "__main__":
    unittest.main()
