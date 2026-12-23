#!/usr/bin/env bash
# Build-time template only. No postgres/initdb/pg_ctl executable enters
# this experimental development runtime. Not used by Linux NuGet packing.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
[[ $# == 1 ]] || { echo "Usage: $0 Windows-build-directory" >&2; exit 2; }
build="$(realpath "$1")"
install="$build/pglite-rs/native/out/install"
stage="$build/development"
[[ ! -e "$stage" ]]
mkdir -p "$stage/runtime/share" "$stage/runtime/lib/postgresql" "$stage/native"
# Avoid colliding with the managed PgInline.dll on Windows when the SDK
# flattens native assets into a RID-specific publish directory.
cp "$build/bridge/pginline_native.dll" "$stage/native/pginline_native.dll"
cp -aL "$install/share/postgresql" "$stage/runtime/share/"
# PL/pgSQL is already linked into the engine's private static registry.
# An extensionless locator lets dfmgr resolve $libdir/plpgsql without
# shipping a second DLL or confusing NuGet's assembly classification.
printf 'PgInline static PL/pgSQL; linked into pginline_native.dll, not an executable module.\n' > "$stage/runtime/lib/postgresql/plpgsql"
# dfmgr resolves $libdir/vector via a real filesystem entry, then our
# private loader returns the statically linked registry. This is an
# explicitly non-executable locator, not a dummy DLL or an external module.
vector="$build/pgvector"
[[ "$(git -C "$vector" rev-parse HEAD)" == "$PGVECTOR_REVISION" ]]
printf 'PgInline static pgvector %s\nRevision: %s\nLinked into pginline_native.dll; not an executable module.\n' \
    "$PGVECTOR_VERSION" "$PGVECTOR_REVISION" > "$stage/runtime/lib/postgresql/vector"
mkdir -p "$stage/runtime/share/postgresql/extension"
cp "$vector/vector.control" "$stage/runtime/share/postgresql/extension/"
cp "$vector/sql/vector.sql" "$stage/runtime/share/postgresql/extension/vector--$PGVECTOR_VERSION.sql"
cp "$vector/sql/"*--*--*.sql "$stage/runtime/share/postgresql/extension/"
mkdir "$stage/notices"
cp "$vector/LICENSE" "$stage/notices/pgvector-LICENSE"
fixture="$(mktemp -d "$build/seed-dev.XXXXXX")"
trap 'rm -rf -- "$fixture"' EXIT
export LC_ALL=C LANG=C TZ=UTC
"$install/bin/initdb.exe" --encoding=UTF8 --locale=C --locale-provider=libc --auth=trust -U postgres \
    --wal-segsize=16 -D "$(cygpath -aw "$fixture/data")" > "$build/dev-initdb.log" 2>&1
"$install/bin/pg_controldata.exe" "$(cygpath -aw "$fixture/data")" > "$build/dev-control.log"
python3 - "$stage" "$fixture/data" "$POSTGRES_VERSION" "$build/dev-control.log" <<'PY'
import hashlib
import json
from pathlib import Path
import stat
import sys
import zipfile
stage, seed = map(Path, sys.argv[1:3])
version = sys.argv[3]
control = Path(sys.argv[4]).read_text()
if not any(line.startswith("Database cluster state:") and line.split(":",1)[1].strip() == "shut down" for line in control.splitlines()):
    raise SystemExit("Unclean build-time Windows seed")
if (seed / "PG_VERSION").read_text().strip() != "17" or (seed / "postmaster.pid").exists():
    raise SystemExit("Wrong build-time Windows seed")
runtime = stage / "runtime"
total = 0
with zipfile.ZipFile(runtime / "pginline-template.zip", "x", zipfile.ZIP_DEFLATED) as out:
    for path in sorted(seed.rglob("*")):
        if path.is_symlink() or not (path.is_dir() or path.is_file()):
            raise SystemExit(f"Unexpected seed entry: {path}")
        relative = path.relative_to(seed).as_posix()
        if path.is_dir():
            info = zipfile.ZipInfo(relative + "/")
            info.create_system = 3
            info.external_attr = (stat.S_IFDIR | 0o700) << 16 | 0x10
            out.writestr(info, b"")
        else:
            total += path.stat().st_size
            if total > 256*1024*1024:
                raise SystemExit("Windows seed too large")
            out.write(path, relative)
def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream,"sha256").hexdigest()
files = {}
for path in sorted(runtime.rglob("*")):
    if path.is_symlink() or not (path.is_dir() or path.is_file()):
        raise SystemExit(f"Unexpected runtime entry: {path}")
    if path.is_file():
        if path.name.lower() in ("initdb.exe","postgres.exe","pg_ctl.exe"):
            raise SystemExit("External PostgreSQL executable in development runtime")
        files[path.relative_to(runtime).as_posix()] = sha(path)
manifest = {"schema":1,"abi":9,"rid":"win-x64","postgresql":version,
            "windows_experimental":True,"native_sha256":sha(stage/"native/pginline_native.dll"),"files":files}
(runtime/"pginline-manifest.json").write_text(json.dumps(manifest,sort_keys=True,indent=2)+"\n")
print("PASS: windows-dll-build-time-template")
PY
