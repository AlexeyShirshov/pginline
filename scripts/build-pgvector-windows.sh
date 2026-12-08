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
# Reuse the literal COPT defines of the pinned native build. In particular
# an extension must use the same exit/longjmp, shared-memory and socket
# trampolines as the embedded backend. Never evaluate shell source here.
copt="$(python3 - "$build/pglite-rs/native/build-libpglite.sh" <<'PY'
from pathlib import Path
import re
import sys
source = Path(sys.argv[1]).read_text()
match = re.search(r'^PGLITE_DEFS="([^"]+)"$', source, re.M)
if not match:
    raise SystemExit("Missing pinned backend COPT definition")
# A backslash-newline is removed by Bash even within double quotes.
# read_text() also normalizes CRLF to LF. Remove only that exact
# continuation, not arbitrary escapes or shell expansions.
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
printf 'pgvector embedded backend defines: %s\n' "$copt"
flags=(-O2 -g -std=gnu11 -DBUILDING_DLL -DWIN32_STACK_RLIMIT=4194304
    -march=x86-64 -mtune=generic -mno-avx -mno-avx2 -mno-fma -mno-f16c
    -fwrapv -fno-strict-aliasing
    "${backend_defs[@]}"
    -I"$configured/src/include" -I"$pg/src/include" -I"$pg/src/include/port/win32"
    -I"$vector/src")
# Explicit baseline x86-64, with no runtime SIMD dispatch. Force pgvector's
# existing uint16 software-half branch, not GCC's _Float16/libgcc helpers.
objects=()
for unit in "${units[@]}"; do
    gcc "${flags[@]}" -DDISABLE_DISPATCH -U__FLT16_MAX__ -ftree-vectorize \
        -fassociative-math -fno-signed-zeros -fno-trapping-math \
        -include "$platform/vector_static.h" \
        -c "$vector/src/$unit.c" -o "$out/pginline_vector_$unit.o"
    objects+=("$out/pginline_vector_$unit.o")
done
# Record the actual object instructions, and reject AVX/F16C instructions
# rather than trusting the compiler options. This is an object-only audit.
objdump -d -M intel "${objects[@]}" > "$build/vector-disassembly.log"
if grep -Eiq '^[[:space:]]*[0-9a-f]+:[[:space:]]+([0-9a-f]{2}[[:space:]]+)+v[a-z][a-z0-9]+[[:space:]]' "$build/vector-disassembly.log"; then
    echo "Non-baseline VEX/EVEX instruction in static pgvector objects" >&2; exit 1
fi
echo "PASS: windows-pgvector-baseline-instructions"
python3 "$root/scripts/generate-vector-registry.py" "$out/registry.c" \
    "$vector/sql/vector.sql" "${objects[@]}"
gcc "${flags[@]}" -c "$out/registry.c" -o "$out/pginline_vector_registry.o"
# Add to the same private archive *before* the external-reference routing
# pass, so vector's CRT/Win32 calls do not bypass the backend isolation.
ar r "$build/libpglite-private-input.a" "${objects[@]}" "$out/pginline_vector_registry.o"
ranlib "$build/libpglite-private-input.a"
sha256sum "${objects[@]}" "$out/pginline_vector_registry.o" > "$build/vector-objects.log"
echo "PASS: windows-pgvector-static-build"
