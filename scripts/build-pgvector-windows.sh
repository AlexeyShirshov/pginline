#!/usr/bin/env bash
# Build static pgvector objects for the exact pinned Windows backend.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
[[ $# == 1 ]] || { echo "Usage: $0 Windows-build-directory" >&2; exit 2; }
build="$(realpath "$1")"
[[ "$MSYSTEM" == UCRT64 && "$(gcc -dumpmachine)" == x86_64-w64-mingw32 ]]
vector="$build/pgvector"
[[ "$(git -C "$vector" rev-parse HEAD)" == "$PGVECTOR_REVISION" ]]
grep -Fx "default_version = '$PGVECTOR_VERSION'" "$vector/vector.control"
pg="$build/pglite-rs/postgres-pglite"
configured="$build/pglite-rs/native/out/build"
platform="$root/native/platform/windows"
out="$build/vector-static"
mkdir "$out"
# Same compilation unit list as the pinned GNU and Windows makefiles.
units=(bitutils bitvec halfutils halfvec hnsw hnswbuild hnswinsert hnswscan
    hnswutils hnswvacuum ivfbuild ivfflat ivfinsert ivfkmeans ivfscan
    ivfutils ivfvacuum sparsevec vector)
[[ "$(find "$vector/src" -maxdepth 1 -name '*.c' | wc -l)" -eq "${#units[@]}" ]]
flags=(-O2 -std=gnu11 -DBUILDING_DLL -D__PGLITE__ -DWIN32_STACK_RLIMIT=4194304
    -I"$configured/src/include" -I"$pg/src/include" -I"$pg/src/include/port/win32"
    -I"$vector/src")
# No machine-specific -march=native. Runtime-dispatched SIMD is separately
# reviewed; use the portable pgvector scalar kernels initially.
objects=()
for unit in "${units[@]}"; do
    gcc "${flags[@]}" -DDISABLE_DISPATCH -ftree-vectorize \
        -fassociative-math -fno-signed-zeros -fno-trapping-math \
        -include "$platform/vector_static.h" \
        -c "$vector/src/$unit.c" -o "$out/pginline_vector_$unit.o"
    objects+=("$out/pginline_vector_$unit.o")
done
python3 "$root/scripts/generate-vector-registry.py" "$out/registry.c" \
    "$vector/sql/vector.sql" "${objects[@]}"
gcc "${flags[@]}" -c "$out/registry.c" -o "$out/pginline_vector_registry.o"
# Add to the same private archive *before* the external-reference routing
# pass, so vector's CRT/Win32 calls do not bypass the backend isolation.
ar r "$build/libpglite-private-input.a" "${objects[@]}" "$out/pginline_vector_registry.o"
ranlib "$build/libpglite-private-input.a"
sha256sum "${objects[@]}" "$out/pginline_vector_registry.o" > "$build/vector-objects.log"
echo "PASS: windows-pgvector-static-build"
