#!/usr/bin/env bash
# Build the test-only consumer extension fixture as a Windows .dll
# (issue #91, step C). This is the authored CI wiring artifact: the
# Windows port workflow builds the fixture with this script (MSYS2
# UCRT64 shell) after the pinned native build. It is NOT shipped payload.
#
# Link contract (step D export/ABI gate, ABI 9): the provider
# pginline_native.dll now exports the generated bounded archive PG
# .def set in addition to the 13 dllexport ABI symbols, and the build
# produces the import library (libpginline.dll.a) from that same export
# table. The fixture links that import library below, so its backend
# reference (__imp_cstring_to_text) resolves against the provider --
# whose staged name is exactly pginline_native.dll, the import name the
# loader binds to the already-loaded engine instance. A stock build
# with unresolved symbols permitted remains a fail-closed negative
# case. Compiling/linking here is compile evidence only; live staged
# load is the CI restaging remainder, not claimed by this script.
set -euo pipefail
[[ $# == 5 ]] || { echo "Usage: $0 <pg-build-include> <pg-source-include> <pg-port-win32-include> <provider-import-lib> <out-dir>" >&2; exit 2; }
[[ "${MSYSTEM:-}" == UCRT64 && "$(gcc -dumpmachine)" == x86_64-w64-mingw32 ]] || {
    echo "Use a native Windows x64 MSYS2 UCRT64 toolchain." >&2; exit 1;
}
build_include="$1"
source_include="$2"
port_include="$3"
provider_import_lib="$4"
out="$5"
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$out"
# Same base flags as scripts/build-pgvector-windows.sh for the pinned
# Windows backend headers (configured tree + source tree + port/win32).
gcc -O2 -std=gnu11 -DBUILDING_DLL -DWIN32_STACK_RLIMIT=4194304 \
    -fwrapv -fno-strict-aliasing \
    -I"$build_include" -I"$source_include" -I"$port_include" \
    -c "$here/consumer_fixture.c" -o "$out/consumer_fixture.o"
# The fixture must reference the backend symbol it calls; the object
# leaves it undefined and the provider import-library link resolves it.
nm -u "$out/consumer_fixture.o" | tee "$out/consumer-fixture-undefined.log"
grep -q "cstring_to_text" "$out/consumer-fixture-undefined.log"
gcc -shared -o "$out/consumer_fixture.dll" "$out/consumer_fixture.o" \
    "$provider_import_lib"
objdump -f "$out/consumer_fixture.dll" | tee "$out/consumer-fixture-pe.log"
grep -q 'file format pei-x86-64' "$out/consumer-fixture-pe.log"
objdump -p "$out/consumer_fixture.dll" > "$out/consumer-fixture-imports.log"
grep -qi 'DLL Name: pginline_native.dll' "$out/consumer-fixture-imports.log"
grep -q "cstring_to_text" "$out/consumer-fixture-imports.log"
cp "$here/consumer_fixture.control" "$here/consumer_fixture--1.0.sql" "$out/"
echo "PASS: consumer-fixture-windows-build (test-only .dll linked against provider import lib; live load CI remainder)"
