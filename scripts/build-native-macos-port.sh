#!/usr/bin/env bash
# Native Darwin source feasibility build; no public dylib or NuGet payload.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/native/upstream.lock"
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
[[ "$("$install/bin/postgres" --version)" == "postgres (PostgreSQL) $POSTGRES_VERSION" ]]
[[ "$("$install/bin/initdb" --version)" == "initdb (PostgreSQL) $POSTGRES_VERSION" ]]
[[ "$(lipo -archs "$engine/libpglite.a")" == "$arch" ]]
# Keep the original archive and standalone build tools untouched.
platform="$root/native/platform/macos"
objcopy="${LLVM_OBJCOPY:-llvm-objcopy}"
command -v "$objcopy" >/dev/null
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$platform" -c "$platform/darwin_paths.c" -o "$output/darwin_paths.o"
python3 "$root/scripts/route-macos-archive.py" "$engine/libpglite.a" \
    "$output/darwin_paths.o" "$output/libpglite-scoped.a" "$output/redirected-symbols.log" \
    --objcopy "$objcopy"
# Dynamic lookup for extensions is acceptable only in this disposable test.
clang -std=c11 -O2 -Wall -Wextra -Werror -D_DARWIN_C_SOURCE \
    -I"$upstream/native" -I"$platform" "$root/tests/native/macos/engine_probe.c" \
    "$output/darwin_paths.o" -Wl,-force_load,"$output/libpglite-scoped.a" \
    -Wl,-export_dynamic -lz -pthread -o "$output/macos_engine_probe"
[[ "$(lipo -archs "$output/macos_engine_probe")" == "$arch" ]]
otool -hv "$output/macos_engine_probe" > "$output/macho-header.log"
otool -L "$output/macos_engine_probe" > "$output/macho-dependencies.log"
nm -u "$engine/libpglite.a" > "$output/archive-undefined-symbols.log"
nm -gU "$output/macos_engine_probe" > "$output/macho-exports.log"
{
    cat "$root/native/upstream.lock"
    printf '\nPORT=%s-foundation\nARCH=%s\n' "$rid" "$arch"
    sw_vers
    clang --version
    xcrun --show-sdk-version
    bison --version
    flex --version
    (cd "$root/native/patches" && shasum -a 256 ./*.patch)
    (cd "$upstream/native/patches" && shasum -a 256 ./*.patch)
    shasum -a 256 "$engine/libpglite.a" "$output/libpglite-scoped.a" "$output/macos_engine_probe"
    "$objcopy" --version
    cat "$output/macho-dependencies.log"
} > "$output/build-info.txt"
echo "PASS: macos-pinned-postgresql-source"
echo "PASS: macos-native-archive-link-$rid"
