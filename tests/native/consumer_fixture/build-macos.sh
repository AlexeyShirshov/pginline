#!/usr/bin/env bash
# Build the test-only consumer extension fixture as a macOS .dylib
# (issue #91, step B). This is the authored CI wiring artifact: the
# macOS port workflow builds the fixture with this script after the
# pinned native build. It is NOT shipped payload.
#
# Link contract (step B2 audit, .pdca/issue-91/rv3/stepB-symbol-audit.md):
# the provider libpginline.dylib currently exports only the 13 ABI
# symbols, so a consumer module built stock-style with
# -undefined dynamic_lookup keeps its backend references undefined and
# dyld fails the load closed until a future bounded provider
# export/ABI gate exports the archive PG symbol surface. Building the
# fixture here is compile evidence only; live load is that gate's CI
# remainder, not claimed by this script.
set -euo pipefail
[[ $# == 3 ]] || { echo "Usage: $0 <pg-build-include> <pg-source-include> <out-dir>" >&2; exit 2; }
[[ "$(uname -s)" == Darwin ]] || { echo "macOS build script requires a Darwin host" >&2; exit 1; }
build_include="$1"
source_include="$2"
out="$3"
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$out"
clang -O2 -fPIC -std=gnu11 -D_DARWIN_C_SOURCE \
    -I"$build_include" -I"$source_include" \
    -c "$here/consumer_fixture.c" -o "$out/consumer_fixture.o"
clang -dynamiclib -undefined dynamic_lookup \
    -o "$out/consumer_fixture.dylib" "$out/consumer_fixture.o"
cp "$here/consumer_fixture.control" "$here/consumer_fixture--1.0.sql" "$out/"
# The fixture must reference the backend symbol it calls; unresolved at
# load time is the documented fail-closed outcome until the export gate.
nm -u "$out/consumer_fixture.dylib" | tee "$out/consumer-fixture-undefined.log"
grep -q "cstring_to_text" "$out/consumer-fixture-undefined.log"
echo "PASS: consumer-fixture-macos-build (test-only .dylib, live load gated on provider symbol exports)"
