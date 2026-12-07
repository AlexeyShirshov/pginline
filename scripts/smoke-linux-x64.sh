#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
if [[ "$(uname -s)" != Linux || "$(uname -m)" != x86_64 ]]; then
    echo "This experiment supports Linux x64 only." >&2
    exit 1
fi
if [[ "$(id -u)" == 0 ]]; then
    echo "Run the experiment as an unprivileged user (initdb cannot run as root)." >&2
    exit 1
fi

tag=engine-06c837c6a303-p3
asset=pglite-x86_64-unknown-linux-gnu.tar.gz
sha=078768ace45226efd8ba650ee683dfe3af2a40bc80c00b84ea74ec418eb25be7
engine="$root/artifacts/pglite-engine/$tag"
runtime="$engine/runtime"
build="$root/artifacts/native-postgres"
mkdir -p "$engine" "$runtime"
if [[ ! -f "$engine/$asset" ]]; then
    curl -fL --retry 3 "https://github.com/Midwess/pglite-rs/releases/download/$tag/$asset" -o "$engine/$asset.tmp"
    mv "$engine/$asset.tmp" "$engine/$asset"
fi
printf '%s  %s\n' "$sha" "$engine/$asset" | sha256sum --check
tar -xzf "$engine/$asset" -C "$engine"
tar -xf "$engine/pglite-runtime.tar" -C "$runtime"
test -f "$engine/libpglite.a"
test -x "$runtime/bin/initdb"
test -x "$runtime/bin/postgres"

cmake -S native -B "$build" -DCMAKE_BUILD_TYPE=Release \
    -DPGINLINE_ENGINE_ARCHIVE="$engine/libpglite.a"
cmake --build "$build" --parallel

# Test fixture only: initdb may invoke a transient postgres bootstrap process.
# The managed test itself must not spawn or connect to a PostgreSQL server.
fixture="$(mktemp -d "$root/artifacts/pginline-smoke.XXXXXX")"
trap 'rm -rf -- "$fixture"' EXIT
"$runtime/bin/initdb" --encoding=UTF8 --locale=C --locale-provider=libc \
    --auth=trust -U postgres -D "$fixture/data"

export PGINLINE_NATIVE_PATH="$build/libpginline.so"
export PGINLINE_RUNTIME_PATH="$runtime"
dotnet run --project tests/PgInline.Smoke --configuration Release -- "$fixture/data"
