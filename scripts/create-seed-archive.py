#!/usr/bin/env python3
"""Create a safe, portable ZIP of a pristine build-time PostgreSQL data seed."""
from __future__ import annotations

import shutil
import stat
import sys
import zipfile
from pathlib import Path, PurePosixPath

MAX_EXPANDED = 256 * 1024 * 1024


def main() -> None:
    if len(sys.argv) != 3:
        raise SystemExit("Usage: create-seed-archive.py initialized-data-directory output.zip")
    root = Path(sys.argv[1]).resolve(strict=True)
    output = Path(sys.argv[2]).resolve()
    if not root.is_dir() or output.exists() or output.is_relative_to(root):
        raise SystemExit("Seed source must be a directory and output must be a new file outside it.")
    if (root / "PG_VERSION").read_text(encoding="ascii").strip() != "17":
        raise SystemExit("Seed must be PostgreSQL 17.")
    for required in ("global/pg_control", "pg_wal"):
        if not (root / required).exists():
            raise SystemExit(f"Seed is missing {required}.")

    entries = sorted(root.rglob("*"), key=lambda p: (len(p.relative_to(root).parts), p.as_posix()))
    seen: set[str] = set()
    total = 0
    output.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(output, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
        for path in entries:
            relative = path.relative_to(root).as_posix()
            pure = PurePosixPath(relative)
            if (not relative or relative.startswith("/") or "\\" in relative or "\0" in relative or
                    any(part in ("", ".", "..") for part in pure.parts)):
                raise SystemExit(f"Unsafe seed path: {relative!r}")
            if relative.casefold() in seen:
                raise SystemExit(f"Duplicate/case-colliding seed path: {relative}")
            seen.add(relative.casefold())
            info = path.lstat()
            if stat.S_ISDIR(info.st_mode):
                name = relative + "/"
                item = zipfile.ZipInfo(name)
                item.create_system = 3
                item.external_attr = (stat.S_IFDIR | 0o700) << 16
                item.compress_type = zipfile.ZIP_DEFLATED
                archive.writestr(item, b"")
                continue
            if not stat.S_ISREG(info.st_mode):
                raise SystemExit(f"Seed contains a symlink or non-regular file: {relative}")
            if info.st_size < 0 or info.st_size > MAX_EXPANDED - total:
                raise SystemExit("Expanded PostgreSQL seed exceeds 256 MiB.")
            total += info.st_size
            item = zipfile.ZipInfo(relative)
            item.create_system = 3
            item.external_attr = (stat.S_IFREG | 0o600) << 16
            item.compress_type = zipfile.ZIP_DEFLATED
            with path.open("rb") as source, archive.open(item, "w") as target:
                shutil.copyfileobj(source, target, length=1024 * 1024)

    if not output.is_file() or output.stat().st_size == 0:
        raise SystemExit("Seed archive was not created.")
    print(f"PASS: postgres-seed-archive files={len(entries)} expanded={total} bytes={output.stat().st_size}")


if __name__ == "__main__":
    main()
