"""Verify the exact Linux x64 and ARM64 release payload before NuGet deployment."""
import argparse
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import stat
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


RIDS = {"linux-x64": 62, "linux-arm64": 183}


def verify_elf(package, path, machine):
    with package.open(path) as stream:
        header = stream.read(20)
    require(len(header) == 20 and header[:6] == b"\x7fELF\x02\x01"
            and int.from_bytes(header[16:18], "little") == 3
            and int.from_bytes(header[18:20], "little") == machine,
            f"Wrong ELF architecture or file type: {path}")


def verify_rid(package, names, rid, machine):
    prefix = f"pginline-runtime/{rid}/"
    native = f"runtimes/{rid}/native/libpginline.so"
    notice = f"notices/{rid}/"
    required = {
        native, prefix + "pginline-manifest.json", prefix + "pginline-template.zip",
        prefix + "share/postgresql/postgres.bki",
        prefix + "lib/postgresql/plpgsql.so", prefix + "lib/postgresql/vector.so",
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
            and manifest["glibc_min"] == "2.39",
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
    for binary in (native, prefix + "lib/postgresql/plpgsql.so", prefix + "lib/postgresql/vector.so"):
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
        require("lib/net10.0/PgInline.dll" in names, "Missing managed provider assembly.")
        native_names = {name for name in names if name.startswith("runtimes/") and not name.endswith("/")}
        expected_native = {f"runtimes/{rid}/native/libpginline.so" for rid in RIDS}
        require(native_names <= expected_native, "Unexpected native RID or payload.")
        for prefix in ("pginline-runtime/", "notices/"):
            require(not any(name.startswith(prefix) and not name.endswith("/")
                            and not any(name.startswith(f"{prefix}{rid}/") for rid in RIDS)
                            for name in names), f"Unexpected RID in {prefix}")
        if args.release:
            require(native_names == expected_native, "Publication blocked: both Linux native architectures are required.")
            require({"buildTransitive/PgInline.targets", "THIRD-PARTY-NOTICES.txt", "build-info.txt"} <= names,
                    "Publication blocked: missing root package metadata.")
            for rid, machine in RIDS.items():
                verify_rid(package, names, rid, machine)
            require(not any(PurePosixPath(name).name in ("postgres", "initdb", "pg_ctl")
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
