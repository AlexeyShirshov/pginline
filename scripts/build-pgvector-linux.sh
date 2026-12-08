#!/usr/bin/env bash
# Build the reviewed extension as an ELF module resolving all backend symbols
# from the same private libpginline.so. Do not link a second backend or libpq.
set -euo pipefail
build="$(realpath "$1")"
src="$build/pgvector"
pg="$build/pglite-rs/postgres-pglite"
configured="$build/pglite-rs/native/out/build"
out="$build/extension"
mkdir -p "$out"
test -f "$configured/src/include/pg_config.h"
test -f "$build/bridge/libpginline.so"
# Explicit inventory from the pinned upstream Makefile.
sources=(bitutils bitvec halfutils halfvec hnsw hnswbuild hnswinsert hnswscan hnswutils hnswvacuum ivfbuild ivfflat ivfinsert ivfkmeans ivfscan ivfutils ivfvacuum sparsevec vector)
objects=()
for name in "${sources[@]}"; do
    gcc -O2 -fPIC -D_GNU_SOURCE -D__PGLITE__ -U_FORTIFY_SOURCE \
        -ftree-vectorize -fassociative-math -fno-signed-zeros -fno-trapping-math \
        -I"$configured/src/include" -I"$pg/src/include" \
        -c "$src/src/$name.c" -o "$out/$name.o"
    objects+=("$out/$name.o")
done
gcc -shared -Wl,-z,defs -Wl,-Bsymbolic -o "$out/vector.so" \
    "${objects[@]}" "$build/bridge/libpginline.so" -lm
readelf -d "$out/vector.so" | grep -q 'Shared library: \[libpginline.so\]'
echo "PASS: pgvector-native-build"
