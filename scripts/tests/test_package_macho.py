"""Verify the thin Mach-O release gate using synthetic headers only."""
import importlib.util
from pathlib import Path
import struct
import unittest

spec = importlib.util.spec_from_file_location(
    "verify_nuget_package", Path(__file__).resolve().parents[1] / "verify-nuget-package.py")
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


def binary(cpu=0x0100000C, filetype=6, minos=13 << 16, platform=1,
           name=b"@rpath/libpginline.dylib", signed=True):
    name += b"\0"
    name += b"\0" * ((-len(name)) % 8)
    identity = struct.pack("<6I", 0x0d, 24 + len(name), 24, 0, 0, 0) + name
    build = struct.pack("<6I", 0x32, 24, platform, minos, 15 << 16, 0)
    commands = identity + build
    signature = b""
    if signed:
        start = 32 + len(commands) + 16
        signature = b"\xfa\xde\x0c\xc0"
        commands += struct.pack("<4I", 0x1d, 16, start, len(signature))
    return struct.pack("<8I", 0xfeedfacf, cpu, 0, filetype, 3 if signed else 2,
                       len(commands), 0, 0) + commands + signature


class MachOHeaderTests(unittest.TestCase):
    def test_supported_thin_dylibs(self):
        for rid in ("osx-x64", "osx-arm64"):
            cpu = verifier.RIDS[rid]
            verifier.verify_macho_data(binary(cpu=cpu), rid, cpu)

    def test_invalid_binaries(self):
        cpu = verifier.RIDS["osx-arm64"]
        invalid = [
            binary(cpu=verifier.RIDS["osx-x64"]), binary(filetype=2),
            binary(minos=14 << 16), binary(platform=2), binary(name=b"/tmp/libpginline.dylib"),
            binary(signed=False), binary()[:31], binary()[:-1],
            b"\xca\xfe\xba\xbe" + binary()[4:],
        ]
        for i, payload in enumerate(invalid):
            with self.subTest(i=i), self.assertRaises(SystemExit):
                verifier.verify_macho_data(payload, "invalid", cpu)

    def test_invalid_command_size(self):
        data = bytearray(binary())
        struct.pack_into("<I", data, 36, 0)
        with self.assertRaises(SystemExit):
            verifier.verify_macho_data(data, "invalid", verifier.RIDS["osx-arm64"])


if __name__ == "__main__":
    unittest.main()
