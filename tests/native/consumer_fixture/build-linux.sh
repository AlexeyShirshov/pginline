#!/usr/bin/env bash
# Build the test-only consumer extension fixture as a Linux .so (issue
# #91, step A CI wiring). This is NOT shipped payload: scripts/smoke-linux.sh
# builds it against the pinned PostgreSQL 17.5 configured headers from the
# same native source build that produced the staged provider, links it
# against that provider (DT_NEEDED libpginline.so, like the bundled
# vector/plpgsql relinks), and points the integration tests at the result
# with PGINLINE_CONSUMER_FIXTURE_DIR. Without this wiring the Linux live
# tests fail closed on the unset variable (CI run 51127183776, linux-arm64).
set -euo pipefail
[[ $# == 4 ]] || { echo "Usage: $0 <pg-build-include> <pg-source-include> <provider-so-dir> <out-dir>" >&2; exit 2; }
[[ "$(uname -s)" == Linux ]] || { echo "Linux build script requires a Linux host" >&2; exit 1; }
build_include="$1"
source_include="$2"
provider_dir="$3"
out="$4"
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$out"
gcc -O2 -fPIC -D_GNU_SOURCE \
    -I"$build_include" -I"$source_include" \
    -c "$here/consumer_fixture.c" -o "$out/consumer_fixture.o"
gcc -shared -Wl,-z,defs -Wl,-Bsymbolic -o "$out/consumer_fixture.so" \
    "$out/consumer_fixture.o" "$provider_dir/libpginline.so" -lm
cp "$here/consumer_fixture.control" "$here/consumer_fixture--1.0.sql" "$out/"
# The fixture must declare its provider dependency (DT_NEEDED) so the
# embedded engine resolves its backend symbols from the loaded provider;
# a stock .so without the link fails closed at load with undefined symbols.
readelf -d "$out/consumer_fixture.so" | tee "$out/consumer-fixture-dependencies.log"
grep -q 'Shared library: \[libpginline.so\]' "$out/consumer-fixture-dependencies.log"
echo "PASS: consumer-fixture-linux-build (test-only .so linked against provider libpginline.so)"
