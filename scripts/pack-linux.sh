#!/usr/bin/env bash
# Pack five independently source-built RID payloads into ONE package.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[[ $# == 3 ]] || { echo "Usage: $0 combined-staging-directory version package-directory" >&2; exit 2; }
stage="$(realpath "$1")"
version="$2"
out="$(realpath -m "$3")"
[[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]
for rid in linux-x64 linux-arm64 win-x64 osx-x64 osx-arm64; do
    native=libpginline.so
    if [[ "$rid" == win-x64 ]]; then native=pginline_native.dll; fi
    if [[ "$rid" == osx-* ]]; then native=libpginline.dylib; fi
    test -f "$stage/$rid/native/$native"
    test -f "$stage/$rid/runtime/pginline-manifest.json"
    test -f "$stage/$rid/runtime/pginline-template.zip"
    test -f "$stage/$rid/THIRD-PARTY-NOTICES.txt"
    test -f "$stage/$rid/build-info.txt"
    grep -Fx "RID=$rid" "$stage/$rid/build-info.txt" >/dev/null
done
# Preserve per-RID provenance; aggregate notices remain visible at package root.
for file in THIRD-PARTY-NOTICES.txt build-info.txt; do
    {
        for rid in linux-x64 linux-arm64 win-x64 osx-x64 osx-arm64; do
            printf '\n===== %s =====\n' "$rid"
            cat "$stage/$rid/$file"
            printf '\n'
        done
    } > "$stage/$file"
done
# Spawn-prototype bin/postgres is staged for dev/smoke payloads but must
# not ship in the package (external database executables are blocked by
# verify-nuget-package.py --release; the spawn gate refuses by name when
# it is absent, like pre-S3 payloads). Strip its manifest inventory entry
# so the packaged manifest matches the packaged file set exactly.
python3 - "$stage" <<'PY'
import json, sys
from pathlib import Path
stage = Path(sys.argv[1])
for rid in ("linux-x64", "linux-arm64"):
    manifest_path = stage / rid / "runtime" / "pginline-manifest.json"
    manifest = json.loads(manifest_path.read_text())
    if manifest.get("files", {}).pop("bin/postgres", None) is not None:
        manifest_path.write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n")
        print(f"Stripped bin/postgres from packaged {rid} manifest inventory.")
PY
mkdir -p "$out"
[[ -z "$(find "$out" -maxdepth 1 -name '*.nupkg' -print -quit)" ]] || {
    echo "Choose a fresh package output directory." >&2; exit 1;
}
dotnet pack "$root/src/PgInline/PgInline.csproj" -c Release \
    -p:ContinuousIntegrationBuild=true \
    -p:PgInlinePackageRoot="$stage" \
    -p:PackageVersion="$version" -p:Version="$version" \
    -o "$out"
python3 "$root/scripts/verify-nuget-package.py" "$out" "$version" --release
echo "PASS: multi-rid-package-payload"
