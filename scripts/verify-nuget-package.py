"""Verify the exact five-RID Linux, Windows and macOS release payload before NuGet deployment."""
import argparse
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import stat
import struct
import xml.etree.ElementTree as ET
import zipfile


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def digest(archive, name):
    with archive.open(name) as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def safe_path(name):
    return bool(name) and "\\" not in name and "\0" not in name and \
        all(p not in ("", ".", "..") for p in name.split("/"))


def verify_seed(package, path, major):
    with zipfile.ZipFile(io.BytesIO(package.read(path))) as seed:
        entries = seed.infolist()
        names = {entry.filename for entry in entries}
        require(len(names) == len(entries), "Duplicate cluster seed entries.")
        require({"PG_VERSION", "global/pg_control", "pg_wal/", "base/1/PG_VERSION"} <= names,
                "Incomplete PostgreSQL template.")
        require("postmaster.pid" not in names and "postmaster.opts" not in names and
                ".pginline-seed-copy" not in names, "Template is not pristine.")
        require(seed.read("PG_VERSION").decode().strip() == major, "Template major version mismatch.")
        require(sum(entry.file_size for entry in entries) <= 256 * 1024 * 1024,
                "Cluster seed is too large.")
        for entry in entries:
            name = entry.filename.rstrip("/") if entry.is_dir() else entry.filename
            kind = stat.S_IFMT(entry.external_attr >> 16)
            require(safe_path(name) and kind in (0, stat.S_IFDIR if entry.is_dir() else stat.S_IFREG),
                    "Invalid template archive path or file type.")
        require(seed.testzip() is None, "Template CRC verification failed.")


RIDS = {"linux-x64": 62, "linux-arm64": 183, "win-x64": 0x8664,
        "osx-x64": 0x01000007, "osx-arm64": 0x0100000C}


def native_path(rid):
    name = "pginline_native.dll" if rid == "win-x64" else "libpginline.dylib" if rid.startswith("osx-") else "libpginline.so"
    return f"runtimes/{rid}/native/{name}"


def verify_publish_names(native, managed):
    native_name = PurePosixPath(native).name.casefold()
    managed_names = {PurePosixPath(path).name.casefold() for path in managed}
    require(native_name not in managed_names,
            f"Native asset conflicts with a managed assembly in RID-specific publish: {native}")


def verify_pe(package, path, machine):
    with package.open(path) as stream:
        data = stream.read()
    require(len(data) >= 64 and data[:2] == b"MZ", f"Missing DOS header: {path}")
    offset = int.from_bytes(data[60:64], "little")
    require(offset >= 64 and offset + 26 <= len(data)
            and data[offset:offset+4] == bytes.fromhex("50 45 00 00")
            and int.from_bytes(data[offset+4:offset+6], "little") == machine
            and int.from_bytes(data[offset+20:offset+22], "little") >= 2
            and offset + 24 + int.from_bytes(data[offset+20:offset+22], "little") <= len(data)
            and int.from_bytes(data[offset+24:offset+26], "little") == 0x20b
            and int.from_bytes(data[offset+22:offset+24], "little") & 0x2000,
            f"Wrong PE architecture or DLL type: {path}")



def verify_elf(package, path, machine):
    with package.open(path) as stream:
        header = stream.read(20)
    require(len(header) == 20 and header[:6] == b"\x7fELF\x02\x01"
            and int.from_bytes(header[16:18], "little") == 3
            and int.from_bytes(header[18:20], "little") == machine,
            f"Wrong ELF architecture or file type: {path}")


def verify_macho_data(data, path, machine):
    # Thin little-endian MH_MAGIC_64 + exact CPU + MH_DYLIB. Reject a
    # universal binary in a per-RID slot and executable/bundle impostors.
    require(len(data) >= 32, f"Truncated Mach-O header: {path}")
    magic, cpu, subtype, filetype, ncmds, sizeofcmds, flags, reserved = struct.unpack_from("<8I", data)
    require(magic == 0xfeedfacf and cpu == machine and filetype == 6,
            f"Wrong Mach-O architecture or file type: {path}")
    require(ncmds > 0 and ncmds <= sizeofcmds // 8 and sizeofcmds <= len(data) - 32,
            f"Invalid Mach-O load commands: {path}")
    offset, end = 32, 32 + sizeofcmds
    identity = None
    minimum = None
    signature = False
    for _ in range(ncmds):
        require(offset + 8 <= end, f"Truncated Mach-O load command: {path}")
        cmd, size = struct.unpack_from("<2I", data, offset)
        require(size >= 8 and size % 8 == 0 and size <= end - offset,
                f"Invalid Mach-O command length: {path}")
        if cmd == 0x0d:  # LC_ID_DYLIB
            require(size >= 24 and identity is None, f"Invalid Mach-O dylib ID: {path}")
            name_offset = struct.unpack_from("<I", data, offset + 8)[0]
            require(24 <= name_offset < size, f"Invalid Mach-O dylib name offset: {path}")
            name = data[offset + name_offset:offset + size]
            require(b"\0" in name, f"Unterminated Mach-O dylib name: {path}")
            identity = name.split(b"\0", 1)[0]
        elif cmd == 0x32:  # LC_BUILD_VERSION
            require(size >= 24 and minimum is None, f"Invalid Mach-O build version: {path}")
            platform, minimum = struct.unpack_from("<2I", data, offset + 8)
            require(platform == 1, f"Mach-O is not a macOS binary: {path}")
        elif cmd == 0x24:  # LC_VERSION_MIN_MACOSX
            require(size >= 16 and minimum is None, f"Invalid Mach-O minimum version: {path}")
            minimum = struct.unpack_from("<I", data, offset + 8)[0]
        elif cmd == 0x1d:  # LC_CODE_SIGNATURE
            require(size >= 16 and not signature, f"Invalid Mach-O signature command: {path}")
            start, length = struct.unpack_from("<2I", data, offset + 8)
            require(start >= end and length > 0 and start <= len(data) and length <= len(data) - start,
                    f"Missing Mach-O signature data: {path}")
            signature = True
        offset += size
    require(offset == end and identity == b"@rpath/libpginline.dylib" and
            minimum is not None and 0 < minimum <= (13 << 16) and signature,
            f"Wrong Mach-O install name, minimum OS or signature: {path}")


def verify_macho(package, path, machine):
    verify_macho_data(package.read(path), path, machine)


def verify_rid(package, names, rid, machine):
    prefix = f"pginline-runtime/{rid}/"
    native = native_path(rid)
    windows = rid == "win-x64"
    macos = rid.startswith("osx-")
    plpgsql = "plpgsql" if windows else "plpgsql.dylib" if macos else "plpgsql.so"
    vector = "vector" if windows else "vector.dylib" if macos else "vector.so"
    notice = f"notices/{rid}/"
    required = {
        native, prefix + "pginline-manifest.json", prefix + "pginline-template.zip",
        prefix + "share/postgresql/postgres.bki",
        prefix + "lib/postgresql/" + plpgsql, prefix + "lib/postgresql/" + vector,
        prefix + "share/postgresql/extension/vector.control",
        prefix + "share/postgresql/extension/vector--0.8.2.sql",
        notice + "pgvector-LICENSE", notice + "upstream.lock",
        notice + "postgresql-COPYRIGHT", notice + "pglite-rs-LICENSE",
        notice + "PgInline-LICENSE", notice + "seed-control.txt",
        notice + "postgresql/src/backend/regex/COPYRIGHT", notice + "build-info.txt",
    }
    require(required <= names, f"Publication blocked: missing {rid} payload: "
            + ", ".join(sorted(required - names)))
    manifest = json.loads(package.read(prefix + "pginline-manifest.json"))
    require(manifest["schema"] == 1 and manifest["rid"] == rid
            and manifest["abi"] == 8 and manifest["postgresql"] == "17.5"
            and (manifest.get("windows_experimental") is True if windows
                 else manifest.get("macos_min") == "13.0" if macos
                 else manifest.get("glibc_min") == "2.39"),
            f"Publication blocked: incompatible {rid} runtime manifest.")
    require(digest(package, native) == manifest["native_sha256"],
            f"Publication blocked: {rid} native engine checksum mismatch.")
    runtime_names = {name[len(prefix):] for name in names if name.startswith(prefix)
                     and not name.endswith("/") and name != prefix + "pginline-manifest.json"}
    require(runtime_names == set(manifest["files"]), f"{rid} runtime manifest/file inventory mismatch.")
    for relative, expected in manifest["files"].items():
        require(safe_path(relative) and re.fullmatch(r"[a-f0-9]{64}", expected)
                and digest(package, prefix + relative) == expected,
                f"Publication blocked: invalid {rid} runtime file {relative}.")
    if windows:
        verify_pe(package, native, machine)
        require(prefix + "lib/postgresql/plpgsql.dll" not in names,
                "Unexpected standalone PL/pgSQL DLL in Windows runtime.")
        require(package.read(prefix + "lib/postgresql/" + plpgsql).startswith(b"PgInline static PL/pgSQL"),
                "Unexpected executable PL/pgSQL payload in Windows runtime.")
        require(package.read(prefix + "lib/postgresql/" + vector).startswith(b"PgInline static pgvector"),
                "Unexpected executable pgvector payload in Windows runtime.")
        require({notice + "windows-pe-imports.txt", notice + "toolchain-licenses.txt"} <= names,
                "Missing Windows PE/toolchain provenance.")
        require(any(name.startswith(notice + "toolchain/") and name.endswith("/COPYING.RUNTIME") for name in names),
                "Missing GCC Runtime Library Exception.")
    elif macos:
        verify_macho(package, native, machine)
        require(package.read(prefix + "lib/postgresql/" + plpgsql) ==
                b"PgInline static PL/pgSQL; linked into libpginline.dylib, not an executable module.\n",
                "Unexpected executable PL/pgSQL payload in macOS runtime.")
        require(package.read(prefix + "lib/postgresql/" + vector) ==
                b"PgInline static pgvector 0.8.2 locator\n",
                "Unexpected executable pgvector payload in macOS runtime.")
        require({notice + "macos-dependencies.txt", notice + "macos-exports.txt",
                 notice + "macos-load-commands.txt", notice + "macos-signature.txt"} <= names,
                "Missing Darwin link/signature provenance.")
    else:
        for binary in (native, prefix + "lib/postgresql/" + plpgsql, prefix + "lib/postgresql/" + vector):
            verify_elf(package, binary, machine)
    require(f"RID={rid}" in package.read(notice + "build-info.txt").decode("utf-8").splitlines(),
            f"Missing {rid} native build provenance.")
    verify_seed(package, prefix + "pginline-template.zip", "17")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("version")
    parser.add_argument("--release", action="store_true")
    args = parser.parse_args()
    packages = list(args.directory.glob("*.nupkg"))
    require(len(packages) == 1, "Expected exactly one PgInline package.")
    with zipfile.ZipFile(packages[0]) as package:
        entries = package.infolist()
        names = {entry.filename for entry in entries}
        require(len(names) == len(entries), "Duplicate NuGet package entries.")
        require(package.testzip() is None, "Package CRC verification failed.")
        manifests = [name for name in names if "/" not in name and name.endswith(".nuspec")]
        require(len(manifests) == 1, "Expected one NuGet manifest.")
        metadata = ET.fromstring(package.read(manifests[0])).find("{*}metadata")
        require(metadata is not None, "Missing package metadata.")
        require(metadata.findtext("{*}id") == "PgInline", "Unexpected package ID.")
        require(metadata.findtext("{*}version") == args.version, "Unexpected package version.")
        license_node = metadata.find("{*}license")
        require(license_node is not None and license_node.get("type") == "expression"
                and license_node.text == "MIT", "Expected MIT license metadata.")
        require(metadata.findtext("{*}readme") == "README.md", "Missing NuGet README metadata.")
        require("README.md" in names and "LICENSE" in names, "Missing README or LICENSE.")
        require("lib/net10.0/PgInline.dll" in names and "lib/net11.0/PgInline.dll" in names,
                "Missing managed provider assembly.")
        native_names = {name for name in names if name.startswith("runtimes/") and not name.endswith("/")}
        expected_native = {native_path(rid) for rid in RIDS}
        require(native_names <= expected_native, "Unexpected native RID or payload.")
        managed = {name for name in names if name.startswith("lib/") and name.lower().endswith(".dll")}
        for native in native_names:
            verify_publish_names(native, managed)
        for prefix in ("pginline-runtime/", "notices/"):
            require(not any(name.startswith(prefix) and not name.endswith("/")
                            and not any(name.startswith(f"{prefix}{rid}/") for rid in RIDS)
                            for name in names), f"Unexpected RID in {prefix}")
        if args.release:
            require(native_names == expected_native, "Publication blocked: all five native RIDs are required.")
            require({"buildTransitive/PgInline.targets", "THIRD-PARTY-NOTICES.txt", "build-info.txt"} <= names,
                    "Publication blocked: missing root package metadata.")
            for rid, machine in RIDS.items():
                verify_rid(package, names, rid, machine)
            require(not any(PurePosixPath(name).name.lower() in ("postgres", "initdb", "pg_ctl", "pg_controldata", "postgres.exe", "initdb.exe", "pg_ctl.exe", "pg_controldata.exe")
                            for name in names), "External database executables must not be shipped.")
            readme = package.read("README.md").decode("utf-8")
            require("dotnet add package PgInline" in readme and "Linux x64" in readme and "ARM64" in readme
                    and "PgInline.Open" in readme, "README lacks usable installation/platform instructions.")
            notices = package.read("THIRD-PARTY-NOTICES.txt").decode("utf-8")
            require("PostgreSQL" in notices and "pglite-rs" in notices and
                    "regular-expression copyright" in notices, "Missing component notices.")
        print(f"Verified {packages[0].name} ({'release' if args.release else 'CI'} checks).")


if __name__ == "__main__":
    main()
