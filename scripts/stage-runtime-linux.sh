#!/usr/bin/env bash
# Prepare the exact architecture-specific Linux runtime and pristine catalog seed.
# This is a BUILD-time operation: only this script runs initdb/postgres.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
build="$(realpath "$1")"
source "$root/native/upstream.lock"
export LC_ALL=C
install="$build/pglite-rs/native/out/install"
stage="$build/package"
source "$root/scripts/linux-rid.sh"
[[ "$(id -u)" != 0 ]]
test -f "$build/bridge/libpginline.so"
test -f "$build/build-info.txt"
test -x "$install/bin/initdb"
# S3: the install tree must carry the exact bin/postgres the spawn-child
# prototype execs. Failing here is explicit: a staged payload is never
# silently incomplete. Payloads staged before this step have no
# bin/postgres (and an ABI8 manifest); they keep working on the default
# --single path and the spawn gate refuses them by name at open.
test -x "$install/bin/postgres"
test -f "$install/lib/postgresql/plpgsql.so"
test ! -e "$stage"
mkdir -p "$stage/native" "$stage/runtime/share" "$stage/runtime/lib/postgresql" "$stage/notices" "$stage/runtime/bin"
cp "$build/bridge/libpginline.so" "$stage/native/"
# Copy before create-runtime-manifest.py runs: its schema-1 files map then
# records sha256(bin/postgres) automatically, so present/mismatch/missing
# are distinguished by the manifest identity checks downstream.
install -m 0755 "$install/bin/postgres" "$stage/runtime/bin/postgres"
echo "PASS: bin-postgres-staged"
cp -aL "$install/share/postgresql" "$stage/runtime/share/"
# Ship the reviewed PL/pgSQL and pgvector modules, not arbitrary contrib libraries.
# The stock module expects backend symbols in the executable's global scope.
# Relink its pinned PIC objects against our shared engine (DT_NEEDED by SONAME).
# Keep the original installed module untouched for build-time initdb/postgres.
plpgsql_objects="$build/pglite-rs/native/out/build/src/pl/plpgsql/src"
gcc -shared -Wl,-z,defs -o "$stage/runtime/lib/postgresql/plpgsql.so" \
    "$plpgsql_objects/"{pl_comp,pl_exec,pl_funcs,pl_gram,pl_handler,pl_scanner}.o \
    "$stage/native/libpginline.so"
cp "$build/extension/vector.so" "$stage/runtime/lib/postgresql/"
mkdir -p "$stage/runtime/share/postgresql/extension"
cp "$build/pgvector/vector.control" "$stage/runtime/share/postgresql/extension/"
cp "$build/pgvector/sql/vector.sql" "$stage/runtime/share/postgresql/extension/vector--$PGVECTOR_VERSION.sql"
cp "$build/pgvector/sql/"*--*--*.sql "$stage/runtime/share/postgresql/extension/"

# Test actual loader scope before packaging: the module must resolve the same
# backend instance without making backend symbols visible to the host.
python3 - "$stage" <<'PY'
import ctypes
import os
from pathlib import Path
import sys

stage = Path(sys.argv[1])
host = ctypes.CDLL(None)
def require_private():
    try:
        ctypes.c_void_p.in_dll(host, "error_context_stack")
    except ValueError:
        return
    raise SystemExit("PostgreSQL symbols escaped into the host global scope.")

require_private()
engine = ctypes.CDLL(str(stage / "native/libpginline.so"), mode=os.RTLD_NOW | os.RTLD_LOCAL)
module = ctypes.CDLL(str(stage / "runtime/lib/postgresql/plpgsql.so"), mode=os.RTLD_NOW | os.RTLD_LOCAL)
get_address = lambda library: ctypes.addressof(ctypes.c_void_p.in_dll(library, "error_context_stack"))
if get_address(engine) != get_address(module):
    raise SystemExit("PL/pgSQL resolved a different PostgreSQL engine instance.")
require_private()
print("PASS: plpgsql-local-loader")
vector = ctypes.CDLL(str(stage / "runtime/lib/postgresql/vector.so"), mode=os.RTLD_NOW | os.RTLD_LOCAL)
if get_address(engine) != get_address(vector):
    raise SystemExit("pgvector resolved a different PostgreSQL engine instance.")
require_private()
print("PASS: pgvector-local-loader")
PY
cp "$build/notices/"* "$stage/notices/"
cp "$build/build-info.txt" "$stage/build-info.txt"
cp "$root/native/upstream.lock" "$stage/notices/upstream.lock"
pgsource="$build/pglite-rs/postgres-pglite"
# Additional upstream notices associated with bundled engine components.
# Retain the original notice-bearing files verbatim, not a rewritten license.
for file in src/backend/regex/COPYRIGHT src/port/getopt.c src/port/getopt_long.c \
    src/common/sha1.c src/common/sha2.c src/common/md5.c src/port/pg_crc32c_sb8.c \
    src/timezone/README src/timezone/localtime.c src/timezone/private.h \
    src/timezone/strftime.c src/timezone/zic.c src/timezone/data/tzdata.zi; do
    mkdir -p "$stage/notices/postgresql/$(dirname "$file")"
    cp "$pgsource/$file" "$stage/notices/postgresql/$file"
done
# Preserve the pinned project patches and upstream embedding patches.
mkdir "$stage/notices/pginline-patches" "$stage/notices/pglite-rs-patches" "$stage/notices/linux-patches"
cp "$root/native/patches/"*.patch "$stage/notices/pginline-patches/"
cp "$root/native/platform/linux/"*.patch "$stage/notices/linux-patches/"
cp "$build/pglite-rs/native/patches/"*.patch "$stage/notices/pglite-rs-patches/"
# Source distribution licenses for PostgreSQL and the MIT embedding glue.
# OS glibc/zlib and other DT_NEEDED libraries are not bundled.
{
    printf '%s\n' 'PgInline includes the original PostgreSQL engine and catalog data.'
    printf '%s\n\n' 'The following license texts apply to the bundled components.'
    printf '%s\n' '=== PostgreSQL (including default PL/pgSQL and catalog resources) ==='
    cat "$stage/notices/postgresql-COPYRIGHT"
    printf '\n%s\n' '=== Additional PostgreSQL regular-expression copyright ==='
    cat "$stage/notices/postgresql/src/backend/regex/COPYRIGHT"
    printf '\n%s\n' 'Additional original component license notices and source headers are retained under notices/postgresql/ (getopt, cryptographic primitives, CRC and timezone data).'
    printf '\n%s\n' '=== pglite-rs native embedding glue ==='
    cat "$stage/notices/pglite-rs-LICENSE"
    printf '\n%s\n' '=== pgvector ==='
    cat "$stage/notices/pgvector-LICENSE"
    printf '\n%s\n' '=== PgInline ==='
    cat "$stage/notices/PgInline-LICENSE"
    printf '\n%s\n' 'Pinned source, patches and build provenance: notices/ and build-info.txt.'
    printf '%s\n' 'System shared libraries listed in build-info.txt must be provided by the OS.'
} > "$stage/THIRD-PARTY-NOTICES.txt"

# Record actual dependencies and reject unexpected/bundled external libraries.
{
    printf '\nLinux dynamic dependencies (OS-provided):\n'
    ldd "$stage/native/libpginline.so"
    # For dependency inventory only: at runtime the matching SONAME is already loaded.
    LD_LIBRARY_PATH="$stage/native" ldd "$stage/runtime/lib/postgresql/plpgsql.so"
    LD_LIBRARY_PATH="$stage/native" ldd "$stage/runtime/lib/postgresql/vector.so"
} >> "$stage/build-info.txt"
if grep -q 'not found' "$stage/build-info.txt"; then
    echo "Missing native dynamic dependency." >&2; exit 1
fi

python3 "$root/scripts/audit-bootstrap-source.py" "$pgsource"

seed="$(mktemp -d "$build/seed.XXXXXX")"
trap 'rm -rf -- "$seed"' EXIT
"$install/bin/initdb" --encoding=UTF8 --locale=C --locale-provider=libc \
    --auth=trust -U postgres --wal-segsize=16 -D "$seed/data"
"$install/bin/pg_controldata" "$seed/data" > "$stage/notices/seed-control.txt"
python3 "$root/scripts/create-runtime-manifest.py" "$stage" "$seed/data" "$POSTGRES_VERSION" "$PGINLINE_RID"
echo "PASS: build-time-template"
echo "Runtime payload: $stage"
