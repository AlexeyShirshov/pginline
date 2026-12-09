#!/usr/bin/env bash
# Build the pinned extension into the same private Darwin archive.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
[[ $# == 1 && "$(uname -s)" == Darwin ]] || { echo "Usage: $0 macOS-build-directory" >&2; exit 2; }
build="$(cd "$1" && pwd -P)"
vector="$build/pgvector"
pg="$build/pglite-rs/postgres-pglite"
configured="$build/pglite-rs/native/out/build"
install="$build/pglite-rs/native/out/install"
platform="$root/native/platform/macos"
out="$build/vector-static"
[[ "$(git -C "$vector" rev-parse HEAD)" == "$PGVECTOR_REVISION" ]]
grep -Fx "default_version = '$PGVECTOR_VERSION'" "$vector/vector.control"
mkdir "$out"
units=(bitutils bitvec halfutils halfvec hnsw hnswbuild hnswinsert hnswscan
    hnswutils hnswvacuum ivfbuild ivfflat ivfinsert ivfkmeans ivfscan
    ivfutils ivfvacuum sparsevec vector)
[[ "$(find "$vector/src" -maxdepth 1 -name '*.c' | wc -l)" -eq "${#units[@]}" ]]
# Reuse the pinned build's literal COPT. Never eval shell source.
copt="$(python3 - "$build/pglite-rs/native/build-libpglite.sh" <<'PY'
from pathlib import Path
import re
import sys
source = Path(sys.argv[1]).read_text()
match = re.search(r'^PGLITE_DEFS="([^"]+)"$', source, re.M)
if not match:
    raise SystemExit("Missing pinned backend COPT definition")
flags = match.group(1).replace("\\\n", "").split()
invalid = [x for x in flags if not re.fullmatch(r"-[DU][A-Za-z_][A-Za-z_0-9]*(?:=[A-Za-z_0-9]+)?", x)]
if invalid:
    raise SystemExit(f"Unexpected nonliteral embedded backend define: {invalid!r}")
if not {"-D__PGLITE__", "-Dlongjmp=pgl_longjmp", "-Dsiglongjmp=pgl_siglongjmp",
        "-Dexit=pgl_exit", "-Dsetitimer=pgl_native_setitimer"} <= set(flags):
    raise SystemExit("Missing required embedded backend defines")
print(" ".join(flags))
PY
)"
read -r -a backend_defs <<< "$copt"
case "$(uname -m)" in
    x86_64) arch_flags=(-arch x86_64 -march=x86-64 -mtune=generic -mno-avx -mno-avx2 -mno-fma -mno-f16c) ;;
    arm64) arch_flags=(-arch arm64 -march=armv8-a) ;;
    *) echo "Unsupported native architecture" >&2; exit 1 ;;
esac
flags=(-O2 -fPIC -std=gnu11 -D_DARWIN_C_SOURCE -fwrapv -fno-strict-aliasing
    "${arch_flags[@]}" "${backend_defs[@]}"
    -I"$configured/src/include" -I"$pg/src/include" -I"$vector/src")
printf 'pgvector embedded backend defines: %s\n' "$copt"
objects=()
for unit in "${units[@]}"; do
    clang "${flags[@]}" -DDISABLE_DISPATCH -U__FLT16_MAX__ -ftree-vectorize \
        -fassociative-math -fno-signed-zeros -fno-trapping-math \
        -include "$platform/vector_static.h" \
        -c "$vector/src/$unit.c" -o "$out/pginline_vector_$unit.o"
    objects+=("$out/pginline_vector_$unit.o")
done
# Record the object ISA. Intel baseline must not acquire VEX/EVEX operations.
if [[ "$(uname -m)" == x86_64 ]]; then
    xcrun llvm-objdump -d --x86-asm-syntax=intel "${objects[@]}" > "$build/vector-disassembly.log"
    if grep -Eiq '^[[:space:]]*[0-9a-f]+:[[:space:]]+([0-9a-f]{2}[[:space:]]+)+v[a-z][a-z0-9]+([[:space:]]|$)' "$build/vector-disassembly.log"; then
        echo "Non-baseline VEX/EVEX instruction in static pgvector" >&2; exit 1
    fi
else
    xcrun llvm-objdump -d "${objects[@]}" > "$build/vector-disassembly.log"
fi
python3 "$root/scripts/generate-vector-registry.py" --macho "$out/registry.c" \
    "$vector/sql/vector.sql" "${objects[@]}"
clang "${flags[@]}" -c "$out/registry.c" -o "$out/pginline_vector_registry.o"
# Route extension imports together with core/PL/pgSQL imports.
libtool -static -o "$build/libpglite-with-extensions.a" \
    "$build/libpglite-with-plpgsql.a" "${objects[@]}" "$out/pginline_vector_registry.o"
# PostgreSQL's dynamic-library-name expansion requires an existing file.
# This is non-executable metadata; the loader never opens a native module.
mkdir -p "$install/share/postgresql/extension" "$install/lib/postgresql"
cp "$vector/vector.control" "$install/share/postgresql/extension/vector.control"
cp "$vector/sql/vector.sql" "$install/share/postgresql/extension/vector--$PGVECTOR_VERSION.sql"
printf 'PgInline static pgvector %s locator\n' "$PGVECTOR_VERSION" > "$install/lib/postgresql/vector.dylib"
chmod 0644 "$install/lib/postgresql/vector.dylib"
shasum -a 256 "${objects[@]}" "$out/pginline_vector_registry.o" \
    "$install/share/postgresql/extension/vector.control" \
    "$install/share/postgresql/extension/vector--$PGVECTOR_VERSION.sql" \
    "$install/lib/postgresql/vector.dylib" > "$build/vector-objects.log"
echo "PASS: macos-pgvector-static-build"
