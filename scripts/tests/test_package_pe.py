"""Exercise the package PE gate with a disposable synthetic ZIP member."""
import importlib.util
import io
from pathlib import Path
import struct
import unittest
import zipfile

spec = importlib.util.spec_from_file_location(
    "verify_nuget_package", Path(__file__).resolve().parents[1] / "verify-nuget-package.py")
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)
NATIVE = "runtimes/win-x64/native/pginline_native.dll"


def header():
    data = bytearray(0x80 + 24 + 0xf0)
    data[:2] = b"MZ"
    struct.pack_into("<I", data, 0x3c, 0x80)
    struct.pack_into("<4sHHIIIHHH", data, 0x80, b"PE\x00\x00", 0x8664, 1,
                     0, 0, 0, 0xf0, 0x2022, 0x20b)
    return data


class PeHeaderTests(unittest.TestCase):
    def verify(self, data):
        package = io.BytesIO()
        with zipfile.ZipFile(package, "w") as archive:
            archive.writestr(NATIVE, data)
        with zipfile.ZipFile(package) as archive:
            verifier.verify_pe(archive, NATIVE, 0x8664)

    def test_publish_names_case_insensitive(self):
        managed = {"lib/net10.0/PgInline.dll", "lib/net11.0/PgInline.dll"}
        verifier.verify_publish_names(NATIVE, managed)
        for conflicting in ("pginline.dll", "PGINLINE.DLL", "PgInline.dll"):
            with self.subTest(conflicting=conflicting):
                with self.assertRaises(SystemExit):
                    verifier.verify_publish_names("runtimes/win-x64/native/" + conflicting, managed)

    def test_valid_x64_dll(self):
        self.verify(header())

    def test_invalid_signatures(self):
        for offset, signature in ((0, b"ZZ"), (0x80, b"PE\\0")):
            with self.subTest(offset=offset):
                data = header()
                data[offset:offset+len(signature)] = signature
                with self.assertRaises(SystemExit):
                    self.verify(data)

    def test_wrong_machine(self):
        for machine in (0x14c, 0xaa64):
            with self.subTest(machine=machine):
                data = header()
                struct.pack_into("<H", data, 0x84, machine)
                with self.assertRaises(SystemExit):
                    self.verify(data)

    def test_executable_not_dll(self):
        data = header()
        struct.pack_into("<H", data, 0x96, 0x22)
        with self.assertRaises(SystemExit):
            self.verify(data)

    def test_pe32_not_pe32_plus(self):
        data = header()
        struct.pack_into("<H", data, 0x98, 0x10b)
        with self.assertRaises(SystemExit):
            self.verify(data)

    def test_truncated_header(self):
        for length in (0, 63, 0x80 + 25, len(header()) - 1):
            with self.subTest(length=length):
                with self.assertRaises(SystemExit):
                    self.verify(header()[:length])

    def test_invalid_pe_offset(self):
        for offset in (0, 0xffffffff):
            with self.subTest(offset=offset):
                data = header()
                struct.pack_into("<I", data, 0x3c, offset)
                with self.assertRaises(SystemExit):
                    self.verify(data)


if __name__ == "__main__":
    unittest.main()
