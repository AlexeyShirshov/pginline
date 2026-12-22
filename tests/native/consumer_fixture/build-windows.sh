#!/usr/bin/env bash
# Build the test-only consumer extension fixture as a Windows .dll
# (issue #91, step C). This is the authored CI wiring artifact: the
# Windows port workflow builds the fixture with this script (MSYS2
# UCRT64 shell) after the pinned native build. It is NOT shipped payload.
#
# Link contract (step C3 audit, .pdca/issue-91/rv3/stepC-symbol-audit.md):
# the provider pginline_native.dll currently exports only the 13 ABI
# symbols (--exclude-all-symbols + dllexport in pginline.h; no .def), so
# this fixture's backend reference (__imp_cstring_to_text) is nowhere
# resolvable: the link below therefore permits the unresolved symbol
# stock-style (the Windows analogue of the macOS dynamic_lookup build)
# and the OS loader fails the staged load closed at import resolution
# until a future bounded provider export/ABI gate exports the archive
# PG symbol surface and the fixture links the provider import library.
# Compiling here is compile evidence only; live load is that gate's CI
# remainder, not claimed by this script.
set -euo pipefail
[[ $# == 4 ]] || { echo "Usage: $0 <pg-build-include> <pg-source-include> <pg-port-win32-include> <out-dir>" >&2; exit 2; }
[[ "${MSYSTEM:-}" == UCRT64 && "$(gcc -dumpmachine)" == x86_64-w64-mingw32 ]] || {
    echo "Use a native Windows x64 MSYS2 UCRT64 toolchain." >&2; exit 1;
}
build_include="$1"
source_include="$2"
port_include="$3"
out="$4"
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$out"
# Same base flags as scripts/build-pgvector-windows.sh for the pinned
# Windows backend headers (configured tree + source tree + port/win32).
gcc -O2 -std=gnu11 -DBUILDING_DLL -DWIN32_STACK_RLIMIT=4194304 \
    -fwrapv -fno-strict-aliasing \
    -I"$build_include" -I"$source_include" -I"$port_include" \
    -c "$here/consumer_fixture.c" -o "$out/consumer_fixture.o"
# The fixture must reference the backend symbol it calls; unresolved at
# load time is the documented fail-closed outcome until the export gate.
nm -u "$out/consumer_fixture.o" | tee "$out/consumer-fixture-undefined.log"
grep -q "cstring_to_text" "$out/consumer-fixture-undefined.log"
gcc -shared -o "$out/consumer_fixture.dll" "$out/consumer_fixture.o" \
    -Wl,--unresolved-symbols=ignore-all
objdump -f "$out/consumer_fixture.dll" | tee "$out/consumer-fixture-pe.log"
grep -q 'file format pei-x86-64' "$out/consumer-fixture-pe.log"
cp "$here/consumer_fixture.control" "$here/consumer_fixture--1.0.sql" "$out/"
echo "PASS: consumer-fixture-windows-build (test-only .dll, live load gated on provider symbol exports)"
