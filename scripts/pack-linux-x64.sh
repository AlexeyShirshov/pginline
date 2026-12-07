#!/usr/bin/env bash
# Pack ONLY the matching, source-built, staged Linux x64 runtime.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[[ $# == 3 ]] || { echo "Usage: $0 source-build-directory version package-directory" >&2; exit 2; }
build="$(realpath "$1")"
version="$2"
out="$(realpath -m "$3")"
[[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]
test -f "$build/package/native/libpginline.so"
test -f "$build/package/runtime/pginline-manifest.json"
test -f "$build/package/runtime/pginline-template.zip"
test -f "$build/package/THIRD-PARTY-NOTICES.txt"
mkdir -p "$out"
[[ -z "$(find "$out" -maxdepth 1 -name '*.nupkg' -print -quit)" ]] || {
    echo "Choose a fresh package output directory." >&2; exit 1;
}
dotnet pack "$root/src/PgInline/PgInline.csproj" -c Release \
    -p:ContinuousIntegrationBuild=true \
    -p:PgInlinePackageRoot="$build/package" \
    -p:PackageVersion="$version" -p:Version="$version" \
    -o "$out"
python3 "$root/scripts/verify-nuget-package.py" "$out" "$version" --release
echo "PASS: linux-x64-package-payload"
