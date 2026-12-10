#!/usr/bin/env bash
# Build the engine from reviewed, pinned C sources; do not download an engine binary.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=../native/upstream.lock
source "$root/native/upstream.lock"

source "$root/scripts/linux-rid.sh"

for tool in git gcc make ar bison flex cmake sha256sum readelf; do
    command -v "$tool" >/dev/null || {
        echo "Missing build dependency: $tool" >&2; exit 1;
    }
done

mkdir -p "$root/artifacts"
output="$(realpath -m "${1:-$root/artifacts/native-$PGINLINE_RID}")"
if [[ "$output" =~ [[:space:]] ]]; then
    echo "Upstream PostgreSQL make build requires a path without whitespace." >&2
    exit 1
fi
mkdir -p "$output"
if [[ -n "$(find "$output" -mindepth 1 -maxdepth 1 -print -quit)" ]]; then
    echo "Choose a fresh, empty output directory: $output" >&2
    exit 1
fi

checkout_pinned() {
    local url="$1" revision="$2" destination="$3"
    git init --quiet "$destination"
    git -C "$destination" remote add origin "$url"
    git -C "$destination" fetch --no-tags --depth=1 origin "$revision"
    git -C "$destination" checkout --quiet --detach "$revision"
    [[ "$(git -C "$destination" rev-parse HEAD)" == "$revision" ]]
}

upstream="$output/pglite-rs"
checkout_pinned "$PGLITE_RS_REPOSITORY" "$PGLITE_RS_REVISION" "$upstream"

# Do not follow the upstream SSH submodule URL; verify the exact gitlink
# and fetch the corresponding public source over HTTPS.
gitlink="$(git -C "$upstream" ls-tree HEAD -- postgres-pglite | awk '$1=="160000" {print $3}')"
[[ "$gitlink" == "$POSTGRES_REVISION" ]] || {
    echo "Pinned PostgreSQL source does not match the embedding patch revision." >&2; exit 1;
}
checkout_pinned "$POSTGRES_REPOSITORY" "$POSTGRES_REVISION" "$upstream/postgres-pglite"

# PgInline-specific and Linux patches apply to the pinned source before upstream patches.
for patch in "$root"/native/patches/*.patch "$root"/native/platform/linux/*.patch; do
    git -C "$upstream/postgres-pglite" apply --check "$patch"
    git -C "$upstream/postgres-pglite" apply "$patch"
done

# Reuse the pinned, reviewed MIT-licensed C build recipe. It applies the
# native patches, compiles position-independent PostgreSQL objects and
# installs the matching catalog, extension and initialization resources.
# Its strict patch mode must also be active outside GitHub Actions.
echo "Building PostgreSQL $POSTGRES_VERSION from pinned sources..."
if ! CC=gcc WITH_ICU=0 GITHUB_ACTIONS=true bash "$upstream/native/build-libpglite.sh" \
    > "$output/upstream-build.log" 2>&1; then
    tail -n 150 "$output/upstream-build.log" >&2
    echo "Full upstream build log: $output/upstream-build.log" >&2
    exit 1
fi

engine="$upstream/native/out"
runtime="$engine/install"
test -f "$engine/libpglite.a"
test -x "$runtime/bin/initdb"
test -x "$runtime/bin/postgres"
test -f "$runtime/share/postgresql/postgres.bki"
[[ "$("$runtime/bin/postgres" --version)" == "postgres (PostgreSQL) $POSTGRES_VERSION" ]]
[[ "$("$runtime/bin/initdb" --version)" == "initdb (PostgreSQL) $POSTGRES_VERSION" ]]

cmake -S "$root/native" -B "$output/bridge" -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_C_COMPILER=gcc -DPGINLINE_ENGINE_ARCHIVE="$engine/libpglite.a" \
    -DPGINLINE_ENGINE_SOURCE="$upstream/postgres-pglite" -DPGINLINE_ENGINE_BUILD="$engine/build"
cmake --build "$output/bridge" --parallel

# Compile the pinned extension against the exact configured backend headers.
# No system pg_config, PostgreSQL installation, or host-specific -march=native.
checkout_pinned "$PGVECTOR_REPOSITORY" "$PGVECTOR_REVISION" "$output/pgvector"
bash "$root/scripts/build-pgvector-linux.sh" "$output"

# Preserve the source/patch provenance used to stage the redistributable runtime.
mkdir "$output/notices"
cp "$upstream/LICENSE" "$output/notices/pglite-rs-LICENSE"
cp "$upstream/postgres-pglite/COPYRIGHT" "$output/notices/postgresql-COPYRIGHT"
cp "$root/LICENSE" "$output/notices/PgInline-LICENSE"
cp "$output/pgvector/LICENSE" "$output/notices/pgvector-LICENSE"
{
    cat "$root/native/upstream.lock"
    printf '\nRID=%s\nLIBC=%s\nKERNEL=%s\n' "$PGINLINE_RID" "$PGINLINE_GLIBC" "$(uname -r)"
    printf '\nBuild tools:\n'
    gcc --version | sed -n '1p'
    cmake --version | sed -n '1p'
    make --version | sed -n '1p'
    bison --version | sed -n '1p'
    flex --version
    printf '\nUpstream patch checksums:\n'
    (cd "$upstream/native/patches" && sha256sum ./*.patch)
    printf '\nPgInline patch checksums:\n'
    (cd "$root/native/patches" && sha256sum ./*.patch)
    printf '\nLinux-specific patch checksums:\n'
    (cd "$root/native/platform/linux" && sha256sum ./*.patch)
    printf '\nPatched PostgreSQL source:\n'
    git -C "$upstream/postgres-pglite" diff --stat
    printf '\nEngine:\n'
    "$runtime/bin/postgres" --version
    sha256sum "$output/bridge/libpginline.so"
    printf '\npgvector extension:\n'
    sha256sum "$output/extension/vector.so"
} > "$output/build-info.txt"

bash "$root/scripts/stage-runtime-linux.sh" "$output"

echo "PASS: source-build"
echo "Native library: $output/bridge/libpginline.so"
echo "Runtime resources: $runtime"
echo "Build provenance: $output/build-info.txt"
