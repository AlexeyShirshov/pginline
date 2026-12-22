#!/usr/bin/env bash
# Native Darwin archive and common ABI dylib; staging is a separate gate.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
export MACOSX_DEPLOYMENT_TARGET="${MACOSX_DEPLOYMENT_TARGET:-13.0}"
[[ "$MACOSX_DEPLOYMENT_TARGET" == 13.0 ]] || { echo "Expected macOS 13.0 deployment baseline" >&2; exit 1; }
[[ $# == 2 ]] || { echo "Usage: $0 osx-arm64|osx-x64 fresh-output-directory" >&2; exit 2; }
rid="$1"
[[ "$(uname -s)" == Darwin && "$(id -u)" != 0 ]]
case "$rid:$(uname -m)" in
    osx-arm64:arm64|osx-x64:x86_64) ;;
    *) echo "Expected native Darwin architecture for $rid" >&2; exit 1 ;;
esac
if [[ "$(sysctl -in sysctl.proc_translated 2>/dev/null || true)" == 1 ]]; then
    echo "Rosetta is not a native port validation runner." >&2
    exit 1
fi
arch="$(uname -m)"
mkdir -p "$2"
output="$(cd "$2" && pwd -P)"
[[ ! "$output" =~ [[:space:]] ]]
[[ -z "$(find "$output" -mindepth 1 -maxdepth 1 -print -quit)" ]]
for tool in git clang make bison flex libtool lipo otool nm shasum python3; do
    command -v "$tool" >/dev/null || { echo "Missing build tool: $tool" >&2; exit 1; }
done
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
# Only the Darwin source build gets this guarded embedded ps_status fix.
# Standalone initdb/postgres keep their original behavior.
for patch in "$root"/native/platform/macos/*.patch; do
    git -C "$upstream/postgres-pglite" apply --check "$patch"
    git -C "$upstream/postgres-pglite" apply "$patch"
done
for patch in "$root"/native/platform/macos/upstream/*.patch; do
    git -C "$upstream" apply --check "$patch"
    git -C "$upstream" apply "$patch"
done
if ! CC=clang WITH_ICU=0 GITHUB_ACTIONS=true bash "$upstream/native/build-libpglite.sh" \
    > "$output/upstream-build.log" 2>&1; then
    tail -n 150 "$output/upstream-build.log" >&2
    exit 1
fi
engine="$upstream/native/out"
install="$engine/install"
test -f "$engine/libpglite.a"
test -x "$install/bin/postgres"
test -x "$install/bin/initdb"
test -x "$install/bin/pg_controldata"
test -f "$install/share/postgresql/postgres.bki"
test -f "$install/lib/postgresql/plpgsql.dylib"
# Generate a pristine build-time seed. Runtime Open only copies this archive
# and re-identifies it in-process; initdb is never launched by the consumer.
seed="$output/seed-template"
mkdir -m 0700 "$seed"
if ! "$install/bin/initdb" --encoding=UTF8 --locale=C --locale-provider=libc \
    --auth=trust -U postgres --wal-segsize=16 -D "$seed" > "$output/seed-initdb.log" 2>&1; then
    cat "$output/seed-initdb.log" >&2
    exit 1
fi
LC_ALL=C "$install/bin/pg_controldata" "$seed" > "$output/seed-control.log"
grep -Eq '^Database cluster state:[[:space:]]*shut down[[:space:]]*$' "$output/seed-control.log"
python3 "$root/scripts/create-seed-archive.py" "$seed" "$install/pginline-template.zip"
rm -rf "$seed"
[[ -s "$install/pginline-template.zip" ]]
[[ "$("$install/bin/postgres" --version)" == "postgres (PostgreSQL) $POSTGRES_VERSION" ]]
[[ "$("$install/bin/initdb" --version)" == "initdb (PostgreSQL) $POSTGRES_VERSION" ]]
[[ "$(lipo -archs "$engine/libpglite.a")" == "$arch" ]]
# Keep the original archive and standalone build tools untouched.
platform="$root/native/platform/macos"
objcopy="${LLVM_OBJCOPY:-llvm-objcopy}"
command -v "$objcopy" >/dev/null
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$platform" -c "$platform/darwin_paths.c" -o "$output/darwin_paths.o"
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$platform" -c "$platform/darwin_environment.c" -o "$output/darwin_environment.o"
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$platform" -c "$platform/darwin_signals.c" -o "$output/darwin_signals.o"
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$engine/build/src/include" -I"$platform" \
    -c "$platform/darwin_process.c" -o "$output/darwin_process.o"
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$platform" -c "$platform/darwin_loader.c" -o "$output/darwin_loader.o"
# The exact PL/pgSQL objects were built by the same PG configuration/COPT.
# Merge them before routing imports so extension code cannot bypass the
# archive's host isolation. Leave the standalone build/install untouched.
plpgsql="$engine/build/src/pl/plpgsql/src"
pl_objects=()
for member in pl_comp pl_exec pl_funcs pl_gram pl_handler pl_scanner; do
    test -f "$plpgsql/$member.o"
    pl_objects+=("$plpgsql/$member.o")
done
libtool -static -o "$output/libpglite-with-plpgsql.a" \
    "$engine/libpglite.a" "${pl_objects[@]}"
checkout_pinned "$PGVECTOR_REPOSITORY" "$PGVECTOR_REVISION" "$output/pgvector"
if ! bash "$root/scripts/build-pgvector-macos.sh" "$output" > "$output/vector-build.log" 2>&1; then
    cat "$output/vector-build.log" >&2
    exit 1
fi
cat "$output/vector-build.log"
# Reuse PostgreSQL's own licensed getopt implementation with private globals.
# The Darwin configuration provides libc getopt variables, so getopt.c must
# not define a second copy: our adapter owns those data symbols instead.
grep -Eq '^#define HAVE_INT_OPTERR 1$' "$engine/build/src/include/pg_config.h"
clang -O2 -fPIC -D_DARWIN_C_SOURCE \
    -Dgetopt=pginline_darwin_redirect_getopt \
    -Doptind=pginline_darwin_redirect_optind -Doptarg=pginline_darwin_redirect_optarg \
    -Dopterr=pginline_darwin_redirect_opterr -Doptopt=pginline_darwin_redirect_optopt \
    -Doptreset=pginline_darwin_redirect_optreset \
    -I"$engine/build/src/include" -I"$upstream/postgres-pglite/src/include" \
    -c "$upstream/postgres-pglite/src/port/getopt.c" -o "$output/darwin_getopt.o"
python3 "$root/scripts/route-macos-archive.py" "$output/libpglite-with-extensions.a" \
    "$output/darwin_paths.o" "$output/libpglite-scoped.a" "$output/redirected-symbols.log" \
    --extra-adapter "$output/darwin_environment.o" --extra-adapter "$output/darwin_getopt.o" \
    --extra-adapter "$output/darwin_signals.o" --extra-adapter "$output/darwin_process.o" \
    --extra-adapter "$output/darwin_loader.o" \
    --objcopy "$objcopy"
# Both reviewed extensions are static and need no OS loader.
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$engine/build/src/include" -I"$upstream/native" -I"$platform" "$root/tests/native/macos/engine_probe.c" \
    "$output/darwin_paths.o" "$output/darwin_environment.o" "$output/darwin_getopt.o" "$output/darwin_signals.o" "$output/darwin_process.o" "$output/darwin_loader.o" \
    -Wl,-force_load,"$output/libpglite-scoped.a" \
    -lz -pthread -o "$output/macos_engine_probe"
[[ "$(lipo -archs "$output/macos_engine_probe")" == "$arch" ]]
otool -hv "$output/macos_engine_probe" > "$output/macho-header.log"
otool -L "$output/macos_engine_probe" > "$output/macho-dependencies.log"
nm -u "$output/libpglite-with-extensions.a" > "$output/archive-undefined-symbols.log"
nm -gU "$output/macos_engine_probe" > "$output/macho-exports.log"

# Build the actual shared common ABI, not an alternative protocol bridge.
# The engine archive exports only the generated bounded PG fragment (step D
# export gate) plus the 13 ABI symbols; its adapters remain private.
mkdir -p "$output/bridge"
# Generate the bounded archive PG export fragment from the scoped archive
# symbol dump; the 13 ABI symbols stay in exports.txt, never duplicated.
nm -g "$output/libpglite-scoped.a" > "$output/provider-archive-symbols.log"
# Intersect with the probe symtab: the archive dump also lists
# hidden-visibility symbols (PL/pgSQL module internals) that ld will not
# export from the dylib; the probe shows the link-level exportable set.
python3 "$root/scripts/generate-provider-exports.py" --macho \
    --intersect-with "$output/macho-exports.log" \
    "$output/bridge/pg-provider-exports.txt" "$output/provider-archive-symbols.log"
LC_ALL=C sort -u "$platform/exports.txt" "$output/bridge/pg-provider-exports.txt" \
    > "$output/bridge/provider-exports.txt"
[[ -z "$(comm -12 <(LC_ALL=C sort "$platform/exports.txt") \
    <(LC_ALL=C sort "$output/bridge/pg-provider-exports.txt"))" ]]
clang -dynamiclib -std=c11 -O2 -fPIC -fvisibility=hidden -D_DARWIN_C_SOURCE \
    -DPGINLINE_BUILD -D__PGLITE__ \
    -I"$root/native/include" -I"$root/native/src" -I"$platform" \
    -I"$engine/build/src/include" -I"$upstream/postgres-pglite/src/include" \
    "$root/native/src/pginline.c" "$root/native/src/postgres_bridge.c" \
    "$root/native/src/pg_diagnostics.c" "$root/native/src/seed.c" "$root/native/src/cancel.c" \
    "$platform/darwin_worker.c" \
    "$output/darwin_paths.o" "$output/darwin_environment.o" "$output/darwin_getopt.o" \
    "$output/darwin_signals.o" "$output/darwin_process.o" "$output/darwin_loader.o" \
    -Wl,-force_load,"$output/libpglite-scoped.a" \
    -Wl,-exported_symbols_list,"$output/bridge/provider-exports.txt" \
    -Wl,-install_name,@rpath/libpginline.dylib -Wl,-undefined,error \
    -lz -pthread -o "$output/bridge/libpginline.dylib"
[[ "$(lipo -archs "$output/bridge/libpginline.dylib")" == "$arch" ]]
otool -hv "$output/bridge/libpginline.dylib" > "$output/provider-macho-header.log"
otool -L "$output/bridge/libpginline.dylib" > "$output/provider-macho-dependencies.log"
nm -gjU "$output/bridge/libpginline.dylib" | LC_ALL=C sort > "$output/provider-exports.log"
diff -u "$output/bridge/provider-exports.txt" "$output/provider-exports.log"
# No executable PL/pgSQL or dynamic lookup requirement.
if grep -Eq 'plpgsql|vector\.dylib|pglite-rs|/opt/homebrew/|/usr/local/Cellar/' "$output/provider-macho-dependencies.log"; then
    echo "Unexpected private or development dependency in the ABI dylib" >&2
    exit 1
fi
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE -pthread \
    -I"$root/native/include" "$root/tests/native/abi_smoke.c" \
    -L"$output/bridge" -Wl,-rpath,"$output/bridge" -lpginline -lproc -o "$output/macos_abi_smoke"
echo "PASS: macos-provider-dylib-abi9"
{
    cat "$root/native/upstream.lock"
    printf '\nPORT=%s-managed-jit-bootstrap\nARCH=%s\nMACOSX_DEPLOYMENT_TARGET=%s\n' "$rid" "$arch" "$MACOSX_DEPLOYMENT_TARGET"
    sw_vers
    clang --version
    xcrun --show-sdk-version
    bison --version
    flex --version
    (cd "$root/native/patches" && shasum -a 256 ./*.patch)
    (cd "$root/native/platform/macos" && shasum -a 256 ./*.patch upstream/*.patch)
    (cd "$upstream/native/patches" && shasum -a 256 ./*.patch)
    shasum -a 256 "$engine/libpglite.a" "$output/libpglite-with-plpgsql.a" "$output/libpglite-with-extensions.a" "$output/libpglite-scoped.a" "$output/macos_engine_probe" "$install/pginline-template.zip" "$output/bridge/pg-provider-exports.txt" "$output/bridge/provider-exports.txt"
    cat "$output/vector-objects.log"
    "$objcopy" --version
    cat "$output/macho-dependencies.log"
    shasum -a 256 "$output/bridge/libpginline.dylib" "$output/macos_abi_smoke"
    cat "$output/provider-macho-dependencies.log"
} > "$output/build-info.txt"
echo "PASS: macos-pinned-postgresql-source"
echo "PASS: macos-native-archive-link-$rid"
