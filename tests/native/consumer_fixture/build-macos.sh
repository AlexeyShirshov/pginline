#!/usr/bin/env bash
# Build the test-only consumer extension fixture as a macOS .dylib
# (issue #91, step B; provider link added step D). This is the authored
# CI wiring artifact: the macOS port workflow builds the fixture with
# this script after the pinned native build. It is NOT shipped payload.
#
# Link contract (step D export/ABI gate, ABI 9): the provider
# libpginline.dylib now exports the generated bounded archive PG symbol
# set in addition to the 13 ABI symbols, so the fixture links two-level
# against the provider (-lpginline with an rpath to the CI build bridge
# directory) and -undefined,error proves its backend references resolve
# at link time. Live staged load remains the CI restaging remainder;
# nothing here claims live macOS load. The former stock
# -undefined dynamic_lookup route remains a fail-closed negative case.
set -euo pipefail
[[ $# == 4 ]] || { echo "Usage: $0 <pg-build-include> <pg-source-include> <provider-dylib-dir> <out-dir>" >&2; exit 2; }
[[ "$(uname -s)" == Darwin ]] || { echo "macOS build script requires a Darwin host" >&2; exit 1; }
build_include="$1"
source_include="$2"
provider_dir="$3"
out="$4"
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$out"
clang -O2 -fPIC -std=gnu11 -D_DARWIN_C_SOURCE \
    -I"$build_include" -I"$source_include" \
    -c "$here/consumer_fixture.c" -o "$out/consumer_fixture.o"
clang -dynamiclib \
    -o "$out/consumer_fixture.dylib" "$out/consumer_fixture.o" \
    -L"$provider_dir" -lpginline -Wl,-rpath,"$provider_dir" \
    -Wl,-undefined,error
cp "$here/consumer_fixture.control" "$here/consumer_fixture--1.0.sql" "$out/"
# The backend reference must be bound to the provider at link time, not
# left undefined for dyld to fail on (the former dynamic_lookup build).
nm -u "$out/consumer_fixture.dylib" | tee "$out/consumer-fixture-undefined.log"
if grep -q "cstring_to_text" "$out/consumer-fixture-undefined.log"; then
    echo "consumer_fixture.dylib leaves cstring_to_text undefined against the provider" >&2; exit 1
fi
otool -L "$out/consumer_fixture.dylib" | tee "$out/consumer-fixture-dependencies.log"
grep -q "libpginline.dylib" "$out/consumer-fixture-dependencies.log"
echo "PASS: consumer-fixture-macos-build (test-only .dylib linked against provider; live load CI remainder)"
