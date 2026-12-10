#!/usr/bin/env bash
# Install the EXACT local PgInline .nupkg; allow Microsoft runtime packs only from NuGet.org.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/scripts/linux-rid.sh"
export PGINLINE_EXPECT_RID="$PGINLINE_RID"
[[ $# == 2 ]] || { echo "Usage: $0 package-directory version" >&2; exit 2; }
packages="$(realpath "$1")"
version="$2"
python3 "$root/scripts/verify-nuget-package.py" "$packages" "$version" --release
fixture="$(mktemp -d "${RUNNER_TEMP:-/tmp}/pginline-consumer.XXXXXX")"
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture"; else echo "Package consumer failure evidence: $fixture" >&2; fi' EXIT
unset PGINLINE_NATIVE_PATH PGINLINE_RUNTIME_PATH
export NUGET_PACKAGES="$fixture/nuget-cache"
export DOTNET_CLI_HOME="$fixture/dotnet-home"
export DOTNET_NOLOGO=true
mkdir -p "$fixture/consumer" "$fixture/unrelated working dir"
# Python writes XML escaping safely, including a package source with spaces.
python3 - "$packages" "$version" "$fixture" <<'PY'
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
source, version, root = sys.argv[1:]
root = Path(root)
config = ET.Element("configuration")
sources = ET.SubElement(config, "packageSources")
ET.SubElement(sources, "clear")
ET.SubElement(sources, "add", key="local-only", value=source)
ET.SubElement(sources, "add", key="dotnet-runtime", value="https://api.nuget.org/v3/index.json")
mapping = ET.SubElement(config, "packageSourceMapping")
local = ET.SubElement(mapping, "packageSource", key="local-only")
ET.SubElement(local, "package", pattern="PgInline")
runtime = ET.SubElement(mapping, "packageSource", key="dotnet-runtime")
for pattern in ("Microsoft.NETCore.App.Runtime.*", "Microsoft.AspNetCore.App.Runtime.*", "Microsoft.NETCore.App.Host.*"):
    ET.SubElement(runtime, "package", pattern=pattern)

ET.ElementTree(config).write(root / "NuGet.Config", encoding="utf-8", xml_declaration=True)
project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
props = ET.SubElement(project, "PropertyGroup")
for key, value in {"OutputType": "Exe", "TargetFramework": "net10.0", "Nullable": "enable",
                   "ImplicitUsings": "enable", "UseAppHost": "false", "NuGetAudit": "false"}.items():
    ET.SubElement(props, key).text = value
ET.SubElement(ET.SubElement(project, "ItemGroup"), "PackageReference",
              Include="PgInline", Version=f"[{version}]")
ET.ElementTree(project).write(root / "consumer/Consumer.csproj", encoding="utf-8")
PY
cp "$root/tests/PgInline.PackageConsumer/Program.cs" "$fixture/consumer/Program.cs"
cp "$root/tests/PgInline.Smoke/RegressionSmoke.cs" "$fixture/consumer/"
cd "$fixture/consumer"
dotnet restore --configfile "$fixture/NuGet.Config" --packages "$NUGET_PACKAGES"
dotnet build --no-restore -c Release -o "$fixture/built app"
dotnet publish --no-restore -c Release -o "$fixture/portable publish"
dotnet restore --configfile "$fixture/NuGet.Config" --packages "$NUGET_PACKAGES" \
    -r "$PGINLINE_RID" -p:SelfContained=false -p:UseAppHost=false
dotnet publish --no-restore -c Release -r "$PGINLINE_RID" --self-contained false \
    -p:UseAppHost=false -o "$fixture/rid publish"
for dir in "$fixture/built app" "$fixture/portable publish"; do
    for rid in linux-x64 linux-arm64; do
        test -f "$dir/pginline-runtime/$rid/pginline-manifest.json"
        test -f "$dir/runtimes/$rid/native/libpginline.so"
    done
    test -f "$dir/pginline-runtime/win-x64/pginline-manifest.json"
    test -f "$dir/runtimes/win-x64/native/pginline_native.dll"
    for rid in osx-x64 osx-arm64; do
        test -f "$dir/pginline-runtime/$rid/pginline-manifest.json"
        test -f "$dir/runtimes/$rid/native/libpginline.dylib"
    done
done
test -f "$fixture/rid publish/libpginline.so"
for rid in linux-x64 linux-arm64 win-x64 osx-x64 osx-arm64; do
    if [[ "$rid" != "$PGINLINE_RID" ]]; then
        test ! -e "$fixture/rid publish/pginline-runtime/$rid"
    fi
done
for dir in "$fixture/built app" "$fixture/portable publish" "$fixture/rid publish"; do
    test -f "$dir/pginline-runtime/$PGINLINE_RID/pginline-manifest.json"
    test -f "$dir/pginline-runtime/$PGINLINE_RID/pginline-template.zip"
    test -f "$dir/pginline-runtime/$PGINLINE_RID/share/postgresql/postgres.bki"
    # Prove the installed output has no bundled external initdb/postgres.
    test -z "$(find "$dir" -type f \( -name initdb -o -name postgres -o -name pg_ctl \) -print -quit)"
done

run_host() (
    local label="$1" app="$2" mode="$3" data="$4"
    cd "$fixture/unrelated working dir"
    strace -f -qq -e trace=process -o "$fixture/$label.trace" \
        "$(command -v dotnet)" "$app/Consumer.dll" "$mode" "$data" | tee "$fixture/$label.log"
    python3 "$root/scripts/verify-host-trace.py" "$fixture/$label.trace"
)
# Nonexistent and empty target directories, ordinary build AND publish output.
run_host first "$fixture/built app" write "$fixture/first data"
run_host reopen "$fixture/rid publish" read "$fixture/first data"
mkdir "$fixture/second data"
run_host second "$fixture/portable publish" write "$fixture/second data"
id_first="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/first.log")"
id_reopen="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/reopen.log")"
id_second="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/second.log")"
[[ -n "$id_first" && "$id_first" == "$id_reopen" && -n "$id_second" && "$id_first" != "$id_second" ]]
echo "PASS: independent-cluster-identities"
echo "PASS: clean-nuget-consumer"

python3 "$root/scripts/smoke-installed-parity.py" "$fixture" "$PGINLINE_RID" jit -- \
    "$(command -v dotnet)" "$fixture/rid publish/Consumer.dll"
if [[ -n "${RUNNER_TEMP:-}" ]]; then
    cp "$fixture/parity-jit.log" "$RUNNER_TEMP/installed-linux-parity.log"
    cp "$fixture/parity-jit.trace" "$RUNNER_TEMP/installed-linux-parity.trace"
fi
echo "PASS: installed-$PGINLINE_RID"
