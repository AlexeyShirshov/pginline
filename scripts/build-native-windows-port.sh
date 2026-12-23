#!/usr/bin/env bash
# Experimental Windows port: build exact PostgreSQL source and the actual
# Windows filesystem/seed components and an experimental provider DLL.
# This build is a development/CI payload only, not a Windows NuGet RID.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
[[ "${MSYSTEM:-}" == UCRT64 && "$(gcc -dumpmachine)" == x86_64-w64-mingw32 ]] || {
    echo "Use a native Windows x64 MSYS2 UCRT64 toolchain." >&2; exit 1;
}
[[ $# == 1 ]] || { echo "Usage: $0 fresh-output-directory" >&2; exit 2; }
output="$(realpath -m "$1")"
[[ ! "$output" =~ [[:space:]] ]] || { echo "Upstream build needs a path without spaces." >&2; exit 1; }
mkdir -p "$output"
[[ -z "$(find "$output" -mindepth 1 -maxdepth 1 -print -quit)" ]]
checkout_pinned() {
    local url="$1" revision="$2" destination="$3"
    git -c core.autocrlf=false init -q "$destination"
    git -C "$destination" config core.autocrlf false
    git -C "$destination" remote add origin "$url"
    git -C "$destination" fetch --no-tags --depth=1 origin "$revision"
    git -C "$destination" checkout -q --detach "$revision"
    [[ "$(git -C "$destination" rev-parse HEAD)" == "$revision" ]]
}
upstream="$output/pglite-rs"
checkout_pinned "$PGLITE_RS_REPOSITORY" "$PGLITE_RS_REVISION" "$upstream"
gitlink="$(git -C "$upstream" ls-tree HEAD -- postgres-pglite | awk '$1=="160000" {print $3}')"
[[ "$gitlink" == "$POSTGRES_REVISION" ]]
checkout_pinned "$POSTGRES_REPOSITORY" "$POSTGRES_REVISION" "$upstream/postgres-pglite"
for patch in "$root"/native/patches/*.patch; do
    git -C "$upstream/postgres-pglite" apply --check "$patch"
    git -C "$upstream/postgres-pglite" apply "$patch"
done
if ! CC=gcc WITH_ICU=0 GITHUB_ACTIONS=true bash "$upstream/native/build-libpglite.sh" > "$output/upstream-build.log" 2>&1; then
    tail -n 150 "$output/upstream-build.log" >&2
    exit 1
fi
engine="$upstream/native/out"
test -f "$engine/libpglite.a"
test -f "$engine/install/share/postgresql/postgres.bki"
test -x "$engine/install/bin/postgres.exe"
test -x "$engine/install/bin/initdb.exe"
test -x "$engine/install/bin/pg_controldata.exe"
[[ "$("$engine/install/bin/postgres.exe" --version | tr -d '\r')" == "postgres (PostgreSQL) $POSTGRES_VERSION" ]]
[[ "$("$engine/install/bin/initdb.exe" --version | tr -d '\r')" == "initdb (PostgreSQL) $POSTGRES_VERSION" ]]
echo "PASS: windows-pinned-postgresql-source"
pg="$upstream/postgres-pglite"
configured="$engine/build"
platform="$root/native/platform/windows"
# Compile the OS boundary independently from PostgreSQL's header remappings.
gcc -std=c11 -O2 -Wall -Wextra -Werror -I"$platform" \
    -c "$platform/win_files.c" -o "$output/win_files.o"
gcc -std=c11 -O2 -Wall -Wextra -Werror -I"$platform" \
    -c "$root/tests/native/windows/port_smoke.c" -o "$output/port_smoke.o"
# Use the exact same configured control/WAL layouts and PostgreSQL CRC
# implementation as the matching initdb, without linking the backend itself.
# Match PostgreSQL's Makefile.win32 include flags. Its portability headers
# provide netinet/in.h, arpa/inet.h and sys/socket.h on MinGW.
gcc -O2 -DFRONTEND -DWIN32_STACK_RLIMIT=4194304 \
    -I"$configured/src/include" -I"$pg/src/include" -I"$pg/src/include/port/win32" \
    -I"$platform" -c "$platform/seed_windows.c" -o "$output/seed_windows.o"
gcc -municode -o "$output/windows_port_smoke.exe" "$output/port_smoke.o" \
    "$output/win_files.o" "$output/seed_windows.o" \
    -Wl,--start-group "$configured/src/common/libpgcommon.a" "$configured/src/port/libpgport.a" -Wl,--end-group \
    -lbcrypt -lws2_32 -lsecur32 -ladvapi32 -lshlwapi -lcrypt32 -lz
objdump -f "$output/windows_port_smoke.exe" | tee "$output/pe-architecture.log"
grep -q 'file format pei-x86-64' "$output/pe-architecture.log"
{
    cat "$root/native/upstream.lock"
    printf '\nPORT=win-x64-foundation\n'
    gcc --version | sed -n '1p'
    (cd "$root/native/patches" && sha256sum ./*.patch)
    sha256sum "$engine/libpglite.a" "$output/windows_port_smoke.exe"
} > "$output/build-info.txt"
echo "PASS: windows-port-component-build"
# Compile and route only the experimental archive. The upstream initdb,
# standalone postgres and original libpglite.a remain unchanged.
gcc -std=c11 -O2 -Wall -Wextra -I"$platform" \
    -c "$platform/win_engine_paths.c" -o "$output/win_engine_paths.o"
# Remove only the known backend portability object from a private copy.
# The original archive and installed frontend/backend executables are not
# changed. The original object would mutate OS and multiple CRT env caches.
cp "$engine/libpglite.a" "$output/libpglite-private-input.a"
[[ "$(ar t "$output/libpglite-private-input.a" | grep -cx 'win32env_srv.o')" == 1 ]]
ar d "$output/libpglite-private-input.a" win32env_srv.o
# The standalone backend's signal listener and persistent timer thread
# cannot coexist with a host application. Replace those exact archive
# members and pgkill; keep the original upstream build evidence untouched.
for member in signal.o timer.o kill_srv.o win32dlopen_srv.o; do
    [[ "$(ar t "$output/libpglite-private-input.a" | grep -cx "$member")" == 1 ]] || {
        echo "Missing or ambiguous private signal object: $member" >&2; exit 1;
    }
    ar d "$output/libpglite-private-input.a" "$member"
done
# Build the reviewed vector extension against these same configured headers,
# not an installed/system PostgreSQL. The static registry is routed with PG.
checkout_pinned "$PGVECTOR_REPOSITORY" "$PGVECTOR_REVISION" "$output/pgvector"
bash "$root/scripts/build-pgvector-windows.sh" "$output" > "$output/vector-build.log" 2>&1 || {
    cat "$output/vector-build.log" >&2; exit 1;
}
cat "$output/vector-build.log"
gcc -O2 -DBUILDING_DLL -D__PGLITE__ -Dsetitimer=pgl_native_setitimer \
    -DWIN32_STACK_RLIMIT=4194304 \
    -I"$configured/src/include" -I"$pg/src/include" -I"$pg/src/include/port/win32" \
    -c "$platform/win_engine_signals.c" -o "$output/win_engine_signals.o"
gcc -O2 -DBUILDING_DLL -D__PGLITE__ -DWIN32_STACK_RLIMIT=4194304 \
    -I"$configured/src/include" -I"$pg/src/include" -I"$pg/src/include/port/win32" \
    -c "$platform/win_engine_loader.c" -o "$output/win_engine_loader.o"
python3 "$root/scripts/route-windows-archive.py" "$output/libpglite-private-input.a" \
    "$output/win_engine_paths.o" "$output/libpglite-scoped.a" "$output/redirected-symbols.log"
cat "$output/redirected-symbols.log"
# Step D export gate: generate the bounded archive PG .def fragment from
# the scoped archive symbol dump; the 13 ABI symbols stay exported via
# dllexport in pginline.h and are never duplicated in the .def.
nm -g --defined-only "$output/libpglite-scoped.a" > "$output/provider-archive-symbols.log"
mkdir -p "$output/bridge"
python3 "$root/scripts/generate-provider-exports.py" \
    "$output/bridge/pg-provider-exports.def" "$output/provider-archive-symbols.log"
# The upstream static archive has a native Windows compatibility path. Link
# it into a disposable executable, never a library that consumers can load.
# The same archive is used by the pinned upstream's Windows Rust linkage,
# but this probe itself is C and has no Rust/ADO.NET dependency.
gcc -std=c11 -O2 -Wall -Wextra -I"$upstream/native" -I"$platform" \
    "$root/tests/native/windows/engine_probe.c" "$output/win_engine_paths.o" "$output/win_files.o" \
    "$output/win_engine_signals.o" "$output/win_engine_loader.o" \
    -Wl,--stack,4194304 -Wl,--whole-archive "$output/libpglite-scoped.a" -Wl,--no-whole-archive \
    -lz -lws2_32 -lsecur32 -ladvapi32 -lshlwapi -lcrypt32 -lbcrypt -ldbghelp -lm \
    -o "$output/windows_engine_probe.exe"
objdump -f "$output/windows_engine_probe.exe" | tee "$output/engine-pe-architecture.log"
grep -q 'file format pei-x86-64' "$output/engine-pe-architecture.log"
sha256sum "$output/libpglite-scoped.a" "$output/windows_engine_probe.exe" >> "$output/build-info.txt"
echo "PASS: windows-native-archive-link"

# Build the SAME native bridge used by Linux, not a second wire/API driver.
# Only platform worker isolation, seed preparation and the thread primitive
# differ. The upstream backend globals and extensions are in one DLL.
mkdir -p "$output/bridge"
common=(-O2 -DPGINLINE_BUILD -I"$root/native/include" -I"$root/native/src" -I"$platform")
pg_headers=(-DBUILDING_DLL -D__PGLITE__ -DWIN32_STACK_RLIMIT=4194304
    -I"$configured/src/include" -I"$pg/src/include" -I"$pg/src/include/port/win32")
for unit in pginline postgres_bridge; do
    gcc -std=gnu11 "${common[@]}" -c "$root/native/src/$unit.c" -o "$output/bridge/$unit.o"
done
for unit in pg_diagnostics cancel; do
    gcc "${common[@]}" "${pg_headers[@]}" -c "$root/native/src/$unit.c" -o "$output/bridge/$unit.o"
done
for unit in win_worker win_seed_abi; do
    gcc -std=gnu11 "${common[@]}" -c "$platform/$unit.c" -o "$output/bridge/$unit.o"
done
# Explicitly link zlib statically; the shared bridge uses native SRWLOCK
# and _beginthreadex rather than depending on a winpthreads DLL.
# The DLL is named pginline_native.dll from the build on, so the import
# name recorded in the import library is exactly the staged provider name
# a consumer extension resolves against at load time (step D link contract).
gcc -shared -static-libgcc -Wl,--exclude-all-symbols -Wl,-Map,"$output/provider-link-map.log" \
    -Wl,--out-implib,"$output/bridge/libpginline.dll.a" \
    -o "$output/bridge/pginline_native.dll" "$output/bridge/"*.o \
    "$output/bridge/pg-provider-exports.def" \
    "$output/win_engine_paths.o" "$output/win_files.o" "$output/seed_windows.o" \
    "$output/win_engine_signals.o" "$output/win_engine_loader.o" \
    -Wl,--whole-archive "$output/libpglite-scoped.a" -Wl,--no-whole-archive \
    -Wl,-Bstatic -lz -Wl,-Bdynamic \
    -lws2_32 -lsecur32 -ladvapi32 -lshlwapi -lcrypt32 -lbcrypt -ldbghelp -lm
objdump -p "$output/bridge/pginline_native.dll" > "$output/provider-pe.log"
objdump -f "$output/bridge/pginline_native.dll" | tee "$output/provider-pe-architecture.log"
grep -q 'file format pei-x86-64' "$output/provider-pe-architecture.log"
for symbol in abi_version buffer_size free prepare_seed sync_directory open exchange exchange_controlled \
    exchange_batch exchange_stream copy cancel close; do
    grep -Eq "[[:space:]]pginline_$symbol\$" "$output/provider-pe.log" || {
        echo "Missing PgInline ABI export: $symbol" >&2; exit 1;
    }
done
if grep -Eiq 'DLL Name: (msys-2\.0|libwinpthread-1|libgcc_s_seh-1|zlib1)\.dll' "$output/provider-pe.log"; then
    echo "Unexpected development toolchain runtime dependency in pginline_native.dll" >&2; exit 1
fi
# Vector's SQL entry points are a private registry, not a public PE ABI.
if grep -Eq '[[:space:]](pginline_vector_magic|pginline_vector_init|pg_finfo_vector_in|vector_in)$' "$output/provider-pe.log"; then
    echo "Private pgvector entry points escaped into the provider export table" >&2; exit 1
fi
# The generated .def fragment must not duplicate the dllexport ABI surface.
if grep -Eq '^[[:space:]]pginline_' "$output/bridge/pg-provider-exports.def"; then
    echo "Generated provider .def duplicates a PgInline ABI/internal symbol" >&2; exit 1
fi
sha256sum "$output/bridge/pginline_native.dll" "$output/bridge/pg-provider-exports.def" >> "$output/build-info.txt"
echo "PASS: windows-provider-dll-abi"

# Link a C host to the exact DLL import library; execute it beside the DLL.
gcc -O2 -std=gnu11 -Wall -Wextra -Werror -municode -I"$root/native/include" \
    "$root/tests/native/windows/failure_probe.c" "$output/bridge/libpginline.dll.a" \
    -o "$output/bridge/windows_failure_probe.exe"
