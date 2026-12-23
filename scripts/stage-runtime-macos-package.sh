#!/usr/bin/env bash
# Stage the independently built/tested Darwin RID. Nothing executable
# except the shared provider is shipped; the extension locators are text.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
[[ $# == 1 && "$(uname -s)" == Darwin ]] || { echo "Usage: $0 macOS-build-directory" >&2; exit 2; }
build="$(cd "$1" && pwd -P)"
case "$(uname -m)" in
    arm64) rid=osx-arm64; arch=arm64 ;;
    x86_64) rid=osx-x64; arch=x86_64 ;;
    *) exit 1 ;;
esac
[[ "$(sysctl -in sysctl.proc_translated 2>/dev/null || true)" != 1 ]]
export LC_ALL=C
install="$build/pglite-rs/native/out/install"
pgsource="$build/pglite-rs/postgres-pglite"
stage="$build/package"
native="$stage/native/libpginline.dylib"
[[ ! -e "$stage" ]]
test -s "$install/pginline-template.zip"
test -s "$build/build-info.txt"
grep -Eq '^Database cluster state:[[:space:]]*shut down[[:space:]]*$' "$build/seed-control.log"
[[ "$(git -C "$build/pgvector" rev-parse HEAD)" == "$PGVECTOR_REVISION" ]]
mkdir -p "$stage/native" "$stage/runtime/share" "$stage/runtime/lib/postgresql" "$stage/notices"
cp "$build/bridge/libpginline.dylib" "$native"
# An ad-hoc signature is sufficient for the tested ordinary .NET hosts;
# Developer ID, notarization and hardened library validation are not claimed.
codesign --force --sign - "$native"
codesign --verify --strict "$native"
[[ "$(lipo -archs "$native")" == "$arch" ]]
[[ "$(otool -D "$native" | tail -n 1)" == '@rpath/libpginline.dylib' ]]
nm -gjU "$native" | LC_ALL=C sort > "$stage/notices/macos-exports.txt"
# Step D: expected exports are the 13 ABI symbols plus the generated
# bounded archive PG fragment from the native build.
diff -u <(LC_ALL=C sort -u "$root/native/platform/macos/exports.txt" \
    "$build/bridge/pg-provider-exports.txt") "$stage/notices/macos-exports.txt"
otool -L "$native" > "$stage/notices/macos-dependencies.txt"
otool -l "$native" > "$stage/notices/macos-load-commands.txt"
codesign -dv --verbose=4 "$native" > "$stage/notices/macos-signature.txt" 2>&1
# Do not accidentally redistribute a developer's Homebrew or build tree.
python3 - "$stage/notices/macos-dependencies.txt" <<'PY'
from pathlib import Path
import sys
lines = Path(sys.argv[1]).read_text().splitlines()[1:]
deps = [line.strip().split(" (compatibility version", 1)[0] for line in lines if line.strip()]
allowed = ("@rpath/libpginline.dylib",)
if not deps or deps[0] != allowed[0] or any(
        not (d in allowed or d.startswith(("/usr/lib/", "/System/Library/Frameworks/")))
        for d in deps):
    raise SystemExit(f"Unexpected Darwin dylib dependencies: {deps}")
PY
cp -RL "$install/share/postgresql" "$stage/runtime/share/"
cp "$install/pginline-template.zip" "$stage/runtime/"
printf 'PgInline static PL/pgSQL; linked into libpginline.dylib, not an executable module.\n' > "$stage/runtime/lib/postgresql/plpgsql.dylib"
cp "$install/lib/postgresql/vector.dylib" "$stage/runtime/lib/postgresql/vector.dylib"
grep -Fx "PgInline static pgvector $PGVECTOR_VERSION locator" "$stage/runtime/lib/postgresql/vector.dylib"
chmod 0644 "$stage/runtime/lib/postgresql/"*.dylib
# Only the reviewed base vector installation is enabled on Darwin at this
# increment, not upgrades from arbitrary external extension versions.
cp "$root/LICENSE" "$stage/notices/PgInline-LICENSE"
cp "$root/native/licenses/postgresql-COPYRIGHT" "$root/native/licenses/pglite-rs-LICENSE" "$stage/notices/"
cp "$build/pgvector/LICENSE" "$stage/notices/pgvector-LICENSE"
cp "$root/native/upstream.lock" "$stage/notices/upstream.lock"
cp "$build/seed-control.log" "$stage/notices/seed-control.txt"
for file in src/backend/regex/COPYRIGHT src/port/getopt.c src/port/getopt_long.c \
    src/common/sha1.c src/common/sha2.c src/common/md5.c src/port/pg_crc32c_sb8.c \
    src/timezone/README src/timezone/localtime.c src/timezone/private.h \
    src/timezone/strftime.c src/timezone/zic.c src/timezone/data/tzdata.zi; do
    mkdir -p "$stage/notices/postgresql/$(dirname "$file")"
    cp "$pgsource/$file" "$stage/notices/postgresql/$file"
done
mkdir "$stage/notices/pginline-patches" "$stage/notices/pglite-rs-patches" "$stage/notices/darwin-patches"
cp "$root/native/patches/"*.patch "$stage/notices/pginline-patches/"
cp "$build/pglite-rs/native/patches/"*.patch "$stage/notices/pglite-rs-patches/"
cp -R "$root/native/platform/macos/." "$stage/notices/darwin-patches/"
{
    cat "$build/build-info.txt"
    printf '\nRID=%s\n' "$rid"
    printf '\nStaged ad-hoc signed native library:\n'
    shasum -a 256 "$native"
    cat "$stage/notices/macos-dependencies.txt" "$stage/notices/macos-signature.txt"
} > "$stage/build-info.txt"
{
    printf '%s\n' 'PgInline includes the original PostgreSQL engine and catalog data.'
    printf '%s\n' 'Additional PostgreSQL regular-expression copyright and original component notices are retained under notices/postgresql/.'
    for notice in postgresql-COPYRIGHT postgresql/src/backend/regex/COPYRIGHT pglite-rs-LICENSE pgvector-LICENSE PgInline-LICENSE; do
        printf '\n=== %s ===\n' "$notice"
        cat "$stage/notices/$notice"
    done
    printf '\nDarwin OS-provided shared libraries are not bundled. Static extension locators and ad-hoc signing are documented in docs/macos-port.md.\n'
} > "$stage/THIRD-PARTY-NOTICES.txt"
python3 - "$root" "$stage" "$rid" "$POSTGRES_VERSION" <<'PY'
import hashlib
import importlib.util
import json
from pathlib import Path
import sys
import zipfile
root, stage = map(Path, sys.argv[1:3])
rid, version = sys.argv[3:]
spec = importlib.util.spec_from_file_location("package_verifier", root / "scripts/verify-nuget-package.py")
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)
native = stage / "native/libpginline.dylib"
runtime = stage / "runtime"
with native.open("rb") as stream:
    verifier.verify_macho_data(stream.read(), str(native), verifier.RIDS[rid])
def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()
files = {}
seen = set()
for path in sorted(runtime.rglob("*")):
    if path.is_symlink() or not (path.is_dir() or path.is_file()):
        raise SystemExit(f"Unexpected runtime entry: {path}")
    relative = path.relative_to(runtime).as_posix()
    if not verifier.safe_path(relative) or relative.casefold() in seen:
        raise SystemExit(f"Invalid or case-colliding runtime entry: {relative}")
    seen.add(relative.casefold())
    if path.is_file():
        if path.name.lower() in ("initdb", "postgres", "pg_ctl", "initdb.exe", "postgres.exe", "pg_ctl.exe"):
            raise SystemExit("External PostgreSQL executable in runtime")
        files[relative] = sha(path)
required = {"pginline-template.zip", "share/postgresql/postgres.bki",
            "lib/postgresql/plpgsql.dylib", "lib/postgresql/vector.dylib",
            "share/postgresql/extension/vector.control", "share/postgresql/extension/vector--0.8.2.sql"}
if not required <= files.keys():
    raise SystemExit(f"Missing runtime files: {required - files.keys()}")
manifest = {"schema": 1, "abi": 9, "rid": rid, "postgresql": version,
            "macos_min": "13.0", "native_sha256": sha(native), "files": files}
(runtime / "pginline-manifest.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n")
print(f"PASS: macos-package-manifest {rid}, {len(files)} runtime files")
PY
echo "PASS: macos-package-stage-$rid"
