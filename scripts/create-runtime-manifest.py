"""Create a bounded, clean template archive and integrity manifest from a pinned build."""
import hashlib
import json
from pathlib import Path
import stat
import subprocess
import re
import platform
import sys
import zipfile


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def regular_files(root):
    for path in sorted(root.rglob("*")):
        require(not path.is_symlink(), f"Unexpected linked runtime/seed path: {path}")
        require(path.is_dir() or path.is_file(), f"Unexpected special runtime/seed path: {path}")
        if path.is_file():
            yield path


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def main():
    stage, seed = map(Path, sys.argv[1:3])
    pg_version, rid = sys.argv[3:5]
    require(rid == {"x86_64": "linux-x64", "aarch64": "linux-arm64"}.get(platform.machine()), "Runtime RID does not match native build host")
    runtime = stage / "runtime"
    require((seed / "PG_VERSION").read_text().strip() == pg_version.split(".")[0], "Seed version mismatch")
    require((seed / "global/pg_control").is_file(), "Missing seed control file")
    require(not (seed / "postmaster.pid").exists() and not (seed / "postmaster.opts").exists(),
            "Seed is not a pristine initdb cluster")
    # pg_controldata is a build-only verification tool.
    control = (stage / "notices/seed-control.txt").read_text()
    require(any(line.startswith("Database cluster state:") and line.split(":", 1)[1].strip() == "shut down"
                for line in control.splitlines()), "Template is not cleanly shut down")
    total = sum(path.stat().st_size for path in regular_files(seed))
    require(total <= 256 * 1024 * 1024, "Template exceeds the runtime expansion limit")

    archive = runtime / "pginline-template.zip"
    with zipfile.ZipFile(archive, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as out:
        for path in sorted(seed.rglob("*")):
            relative = path.relative_to(seed).as_posix()
            if path.is_dir():
                # Preserve empty PG directories that NuGet would otherwise omit.
                info = zipfile.ZipInfo(relative + "/")
                info.create_system = 3
                info.external_attr = (stat.S_IFDIR | 0o700) << 16 | 0x10
                out.writestr(info, b"")
            else:
                out.write(path, relative)
    # Catch accidental cross-architecture payloads and toolchain drift before
    # packaging. ELF64 little-endian ET_DYN with exact machine, and no glibc
    # version requirement newer than the supported Ubuntu 24.04 baseline.
    machine = {"linux-x64": 62, "linux-arm64": 183}[rid]
    for binary in (stage / "native/libpginline.so",
                   runtime / "lib/postgresql/plpgsql.so",
                   runtime / "lib/postgresql/vector.so"):
        with binary.open("rb") as stream:
            header = stream.read(20)
        require(len(header) == 20 and header[:6] == b"\x7fELF\x02\x01"
                and int.from_bytes(header[16:18], "little") == 3
                and int.from_bytes(header[18:20], "little") == machine,
                f"Wrong ELF architecture or file type: {binary}")
        versions = subprocess.check_output(["readelf", "--version-info", "--wide", str(binary)], text=True)
        require("GLIBC_PRIVATE" not in versions, f"Private glibc ABI used by {binary}")
        for version in re.findall(r"Name: GLIBC_(\d+(?:\.\d+)+)\b", versions):
            require(tuple(map(int, version.split("."))) <= (2, 39, 0),
                    f"glibc requirement {version} exceeds 2.39: {binary}")
    print("PASS: linux-elf-libc-baseline")
    manifest = {
        "schema": 1,
        "rid": rid,
        "abi": 8,
        "glibc_min": "2.39",
        "postgresql": pg_version,
        "native_sha256": sha(stage / "native/libpginline.so"),
        "files": {p.relative_to(runtime).as_posix(): sha(p) for p in regular_files(runtime)},
    }
    (runtime / "pginline-manifest.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n")
    print(f"Prepared {len(manifest['files'])} runtime files and {total} seed bytes.")


if __name__ == "__main__":
    main()
