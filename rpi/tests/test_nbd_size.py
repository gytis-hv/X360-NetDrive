import contextlib
import importlib.util
import io
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[1] / "scripts" / "x360-nbd-size.py"
MAXIMUM = 2199023255040
MAXIMUM_4K = 17592186040320
OPTIONS_MAGIC = 0x49484156454F5054
SPEC = importlib.util.spec_from_file_location("x360_nbd_size", SCRIPT)
NBD_SIZE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(NBD_SIZE)


class NbdSizeValidationTests(unittest.TestCase):
    def run_validation(self, size, maximum, sector_bytes=None):
        args = [str(SCRIPT), "synthetic-socket", str(maximum)]
        if sector_bytes is not None:
            args.extend(["--sector-bytes", str(sector_bytes)])
        stdout, stderr = io.StringIO(), io.StringIO()
        with patch.object(sys, "argv", args), patch.object(NBD_SIZE, "export_size", return_value=size):
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                result = NBD_SIZE.main()
        return result, stdout.getvalue().strip(), stderr.getvalue()

    def test_legacy_default_accepts_512_byte_size_without_sector_flag(self):
        result, output, error = self.run_validation(512, MAXIMUM)

        self.assertEqual(result, 0, error)
        self.assertEqual(output, "512")

    def test_accepts_four_kibibyte_aligned_size_and_maximum(self):
        for size in (4096, 8192, MAXIMUM_4K):
            with self.subTest(size=size):
                result, output, error = self.run_validation(size, MAXIMUM_4K, sector_bytes=4096)
                self.assertEqual(result, 0, error)
                self.assertEqual(output, str(size))

    def test_rejects_four_kibibyte_size_aligned_only_to_512_and_maximum_plus_sector(self):
        for size in (512, MAXIMUM_4K + 4096):
            with self.subTest(size=size):
                result, output, error = self.run_validation(size, MAXIMUM_4K, sector_bytes=4096)
                self.assertEqual(result, 1)
                self.assertEqual(output, "")
                self.assertIn("invalid or exceeds", error)


@unittest.skipUnless(hasattr(socket, "AF_UNIX"), "NBD helper tests require Unix domain sockets")
class NbdSizeTests(unittest.TestCase):
    def run_check(self, size, malformed=False, maximum=MAXIMUM, sector_bytes=None):
        with tempfile.TemporaryDirectory() as directory:
            path = str(Path(directory) / "nbd.sock")
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as listener:
                listener.bind(path)
                listener.listen(1)
                errors = []

                def serve():
                    try:
                        with listener.accept()[0] as connection:
                            magic = 0 if malformed else 0x4E42444D41474943
                            connection.sendall(struct.pack(">QQH", magic, OPTIONS_MAGIC, 3))
                            if not malformed:
                                request = bytearray()
                                while len(request) < 20:
                                    part = connection.recv(20 - len(request))
                                    if not part:
                                        raise RuntimeError("client closed before negotiation")
                                    request.extend(part)
                                if request != struct.pack(">IQII", 3, OPTIONS_MAGIC, 1, 0):
                                    raise RuntimeError("unexpected NBD negotiation")
                                connection.sendall(struct.pack(">QH", size, 1))
                    except Exception as error:
                        errors.append(error)

                thread = threading.Thread(target=serve)
                thread.start()
                try:
                    command = [sys.executable, str(SCRIPT), path, str(maximum)]
                    if sector_bytes is not None:
                        command.extend(["--sector-bytes", str(sector_bytes)])
                    result = subprocess.run(
                        command,
                        capture_output=True, text=True, timeout=10,
                    )
                finally:
                    thread.join(timeout=10)
                self.assertFalse(thread.is_alive())
                self.assertEqual(errors, [])
                return result

    def test_accepts_aligned_source_sizes_through_maximum(self):
        for size in (512, MAXIMUM - 512, MAXIMUM):
            with self.subTest(size=size):
                result = self.run_check(size)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), str(size))

    def test_accepts_aligned_four_kibibyte_source_sizes_through_maximum(self):
        for size in (4096, 8192, MAXIMUM_4K - 4096, MAXIMUM_4K):
            with self.subTest(size=size):
                result = self.run_check(size, maximum=MAXIMUM_4K, sector_bytes=4096)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), str(size))

    def test_rejects_four_kibibyte_source_aligned_only_to_512_and_maximum_plus_sector(self):
        for size in (512, MAXIMUM_4K + 4096):
            with self.subTest(size=size):
                result = self.run_check(size, maximum=MAXIMUM_4K, sector_bytes=4096)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("invalid or exceeds", result.stderr)

    def test_rejects_empty_unaligned_and_oversized_sources(self):
        for size in (0, 513, MAXIMUM + 1, MAXIMUM + 512):
            with self.subTest(size=size):
                result = self.run_check(size)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("invalid or exceeds", result.stderr)

    def test_rejects_invalid_negotiation(self):
        result = self.run_check(512, malformed=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("fixed newstyle negotiation", result.stderr)

    def test_rejects_unaligned_maximum(self):
        result = self.run_check(512, maximum=MAXIMUM - 1)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("invalid for 512-byte sectors", result.stderr)


if __name__ == "__main__":
    unittest.main()
