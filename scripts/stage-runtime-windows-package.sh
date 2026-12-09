#!/usr/bin/env bash
# Promote the tested development payload to a redistributable Windows RID.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[[ $# == 1 ]] || { echo "Usage: $0 Windows-build-directory" >&2; exit 2; }
build="$(realpath "$1")"
stage="$build/package"
test -f "$build/development/runtime/pginline-manifest.json"
test ! -e "$stage"
cp -a "$build/development" "$stage"
# PL/pgSQL is statically linked; only a file locator is needed by dfmgr.
# Do not redistribute the unused standalone extension binary.
printf 'PgInline static PL/pgSQL; linked into pginline.dll, not an executable module.\n' > "$stage/runtime/lib/postgresql/plpgsql.dll"
cp "$root/LICENSE" "$stage/notices/PgInline-LICENSE"
cp "$root/native/licenses/postgresql-COPYRIGHT" "$root/native/licenses/pglite-rs-LICENSE" "$stage/notices/"
cp "$root/native/upstream.lock" "$stage/notices/"
cp "$build/dev-control.log" "$stage/notices/seed-control.txt"
pgsource="$build/pglite-rs/postgres-pglite"
for file in src/backend/regex/COPYRIGHT src/port/getopt.c src/port/getopt_long.c \
    src/common/sha1.c src/common/sha2.c src/common/md5.c src/port/pg_crc32c_sb8.c \
    src/timezone/README src/timezone/localtime.c src/timezone/private.h \
    src/timezone/strftime.c src/timezone/zic.c src/timezone/data/tzdata.zi; do
    mkdir -p "$stage/notices/postgresql/$(dirname "$file")"
    cp "$pgsource/$file" "$stage/notices/postgresql/$file"
done
mkdir "$stage/notices/pginline-patches" "$stage/notices/pglite-rs-patches"
cp "$root/native/patches/"*.patch "$stage/notices/pginline-patches/"
cp "$build/pglite-rs/native/patches/"*.patch "$stage/notices/pglite-rs-patches/"
# Retain the installed packages' original licensing files, including the
# GCC Runtime Library Exception and the license for statically linked zlib.
mkdir "$stage/notices/toolchain"
: > "$stage/notices/toolchain-licenses.txt"
# MSYS2 split gcc-libs into libgcc and other individual libraries.
# Accept the installed layout, but never skip the runtime's license.
prefix=mingw-w64-ucrt-x86_64
if pacman -Q "$prefix-libgcc" >/dev/null 2>&1; then
    gcc_runtime="$prefix-libgcc"
else
    gcc_runtime="$prefix-gcc-libs"
fi
for package in "$prefix-gcc" "$gcc_runtime" "$prefix-crt" "$prefix-zlib"; do
    pacman -Q "$package" >> "$stage/notices/toolchain-licenses.txt"
    mkdir "$stage/notices/toolchain/$package"
    inventory="$(pacman -Qlq "$package")"
    copied=0
    while IFS= read -r file; do
        if [[ -f "$file" && "$file" == */share/licenses/* ]]; then
            cp "$file" "$stage/notices/toolchain/$package/$(basename "$file")"
            copied=$((copied + 1))
        fi
    done <<< "$inventory"
    if [[ "$copied" == 0 ]]; then
        echo "Missing original license files for $package" >&2
        exit 1
    fi
done
for package in "$prefix-gcc" "$gcc_runtime"; do
    test -f "$stage/notices/toolchain/$package/COPYING.RUNTIME"
    test -f "$stage/notices/toolchain/$package/COPYING3"
done
test -f "$stage/notices/toolchain/$prefix-crt/COPYING.MinGW-w64-runtime.txt"
test -f "$stage/notices/toolchain/$prefix-zlib/LICENSE"
objdump -p "$stage/native/pginline.dll" > "$stage/notices/windows-pe-imports.txt"
python3 - "$stage" <<'PY'
import hashlib
import json
from pathlib import Path
import re
import sys
stage = Path(sys.argv[1])
pe = (stage / "notices/windows-pe-imports.txt").read_text()
imports = {name.lower() for name in re.findall(r"DLL Name:\s+(\S+)", pe)}
system = {"kernel32.dll", "kernelbase.dll", "ntdll.dll", "advapi32.dll", "bcrypt.dll",
          "crypt32.dll", "dbghelp.dll", "secur32.dll", "sspicli.dll", "shlwapi.dll",
          "ws2_32.dll", "mswsock.dll", "ucrtbase.dll", "msvcrt.dll", "user32.dll",
          "shell32.dll", "psapi.dll", "iphlpapi.dll", "version.dll", "normaliz.dll"}
if not imports or any(name not in system and not re.fullmatch(r"api-ms-win-crt-[a-z0-9-]+\.dll", name) for name in imports):
    raise SystemExit(f"Unreviewed Windows dependencies: {sorted(imports)}")
runtime = stage / "runtime"
manifest_path = runtime / "pginline-manifest.json"
manifest = json.loads(manifest_path.read_text())
locator = runtime / "lib/postgresql/plpgsql.dll"
manifest["files"]["lib/postgresql/plpgsql.dll"] = hashlib.sha256(locator.read_bytes()).hexdigest()
manifest_path.write_text(json.dumps(manifest, sort_keys=True, indent=2) + "\n")
PY
{
    cat "$build/build-info.txt"
    printf '\nRID=win-x64\n'
    cat "$stage/notices/toolchain-licenses.txt"
    printf '\nActual provider DLL imports (OS-provided):\n'
    grep 'DLL Name:' "$stage/notices/windows-pe-imports.txt"
} > "$stage/build-info.txt"
{
    printf '%s\n' 'PgInline includes the original PostgreSQL engine and catalog data.'
    for notice in postgresql-COPYRIGHT postgresql/src/backend/regex/COPYRIGHT pglite-rs-LICENSE pgvector-LICENSE PgInline-LICENSE; do
        printf '\n=== %s ===\n' "$notice"
        cat "$stage/notices/$notice"
    done
    printf '\nAdditional PostgreSQL regular-expression copyright and original component notices are retained under notices/postgresql/.\n'
    printf 'Windows statically linked GCC runtime and zlib licensing files and installed package versions are under notices/toolchain/ and toolchain-licenses.txt.\n'
    printf 'The PE import inventory is under notices/windows-pe-imports.txt; only reviewed Windows OS dependencies are permitted.\n'
} > "$stage/THIRD-PARTY-NOTICES.txt"
echo "PASS: windows-package-stage"
