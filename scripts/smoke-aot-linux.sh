#!/usr/bin/env bash
# Full managed smoke against the actual immutable NuGet candidate under Native
# AOT. Neither a ProjectReference nor a native development override is allowed.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
source "$root/scripts/linux-rid.sh"
[[ $# == 2 ]] || { echo "Usage: $0 package-directory version" >&2; exit 2; }
packages="$(realpath "$1")"
version="$2"
python3 "$root/scripts/verify-nuget-package.py" "$packages" "$version" --release
fixture="$(mktemp -d "${RUNNER_TEMP:-/tmp}/pginline-aot.XXXXXX")"
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture/data" "$fixture/bad-startup" "$fixture/consumer" "$fixture/published" "$fixture/nuget-cache" "$fixture/dotnet-home" "$fixture/host-control" "$fixture/host-write" "$fixture/host-read" "$fixture/host-bad-startup" "$fixture/parity-data" "$fixture/parity-host"; else echo "Native AOT failure evidence: $fixture" >&2; fi' EXIT
unset PGINLINE_NATIVE_PATH PGINLINE_RUNTIME_PATH
export PGINLINE_EXPECT_RID="$PGINLINE_RID"
export PGINLINE_EXPECT_AOT=1
export NUGET_PACKAGES="$fixture/nuget-cache"
export DOTNET_CLI_HOME="$fixture/dotnet-home"
export DOTNET_NOLOGO=true
mkdir -p "$fixture/consumer"
# SDK-selected compiler/framework packs may come from NuGet.org. The exact
# local PgInline package is the ONLY allowed provider, even for AOT restore.
python3 - "$packages" "$version" "$fixture" "$PGINLINE_RID" <<'PY'
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
source, version, root, rid = sys.argv[1:]
root = Path(root)
config = ET.Element("configuration")
sources = ET.SubElement(config, "packageSources")
ET.SubElement(sources, "clear")
ET.SubElement(sources, "add", key="candidate", value=source)
ET.SubElement(sources, "add", key="dotnet-sdk", value="https://api.nuget.org/v3/index.json")
mapping = ET.SubElement(config, "packageSourceMapping")
ET.SubElement(ET.SubElement(mapping, "packageSource", key="candidate"), "package", pattern="PgInline")
sdk = ET.SubElement(mapping, "packageSource", key="dotnet-sdk")
for pattern in ("Microsoft.NETCore.App.Runtime.*", "Microsoft.AspNetCore.App.Runtime.*",
                "Microsoft.NETCore.App.Host.*", "Microsoft.DotNet.ILCompiler",
                f"runtime.{rid}.Microsoft.DotNet.ILCompiler", "Microsoft.NET.ILLink.Tasks"):
    ET.SubElement(sdk, "package", pattern=pattern)
ET.ElementTree(config).write(root / "NuGet.Config", encoding="utf-8", xml_declaration=True)
project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
props = ET.SubElement(project, "PropertyGroup")
for key, value in {
    "OutputType": "Exe", "TargetFramework": "net10.0", "AssemblyName": "PgInlineAotSmoke",
    "RuntimeIdentifier": rid, "SelfContained": "true", "PublishAot": "true",
    "Nullable": "enable", "ImplicitUsings": "enable", "AllowUnsafeBlocks": "true",
    "TreatWarningsAsErrors": "true", "ILLinkTreatWarningsAsErrors": "true",
    "IlcTreatWarningsAsErrors": "true", "TrimmerSingleWarn": "false",
    "EnableTrimAnalyzer": "true", "EnableAotAnalyzer": "true", "NuGetAudit": "false"
}.items():
    ET.SubElement(props, key).text = value
ET.SubElement(ET.SubElement(project, "ItemGroup"), "PackageReference",
              Include="PgInline", Version=f"[{version}]")
ET.ElementTree(project).write(root / "consumer/Consumer.csproj", encoding="utf-8")
PY
cp "$root/tests/PgInline.Smoke/"*.cs "$fixture/consumer/"
cd "$fixture/consumer"
dotnet restore --configfile "$fixture/NuGet.Config" --packages "$NUGET_PACKAGES"
dotnet publish --no-restore -c Release -o "$fixture/published" 2>&1 | tee "$fixture/publish.log"
# Also reject linker warnings that a future SDK might not promote via MSBuild.
if grep -Eiq 'warning[[:space:]]+IL[0-9]+' "$fixture/publish.log"; then
    echo "Native AOT or trimming warning is not permitted." >&2
    exit 1
fi
app="$fixture/published/PgInlineAotSmoke"
test -x "$app"
test -f "$fixture/published/libpginline.so"
test -f "$fixture/published/pginline-runtime/$PGINLINE_RID/pginline-manifest.json"
for other in linux-x64 linux-arm64 win-x64 osx-x64 osx-arm64; do
    if [[ "$other" != "$PGINLINE_RID" ]]; then
        test ! -e "$fixture/published/pginline-runtime/$other"
    fi
done
# No CoreCLR host or external postgres executable in the Native AOT output.
test ! -e "$fixture/published/libcoreclr.so"
test -z "$(find "$fixture/published" -type f \( -name initdb -o -name postgres -o -name pg_ctl \) -print -quit)"
readelf -h "$app" > "$fixture/elf.log"
# Verify ELF architecture independent of the .NET runtime mode assertion.
python3 - "$app" "$PGINLINE_RID" <<'PY'
from pathlib import Path
import sys
with Path(sys.argv[1]).open("rb") as stream:
    header = stream.read(20)
machine = {"linux-x64": 62, "linux-arm64": 183}[sys.argv[2]]
if len(header) != 20 or header[:6] != b"\x7fELF\x02\x01" or int.from_bytes(header[18:20], "little") != machine:
    raise SystemExit("Incorrect Native AOT executable architecture")
PY
printf 'PgInline host stdin sentinel\n' > "$fixture/stdin"
run_host() (
    local mode="$1" data="$2"
    mkdir "$fixture/host-$mode"
    cd "$fixture/host-$mode"
    strace -f -qq -s 4096 -e trace=process -o "$fixture/$mode.trace" \
        "$app" "--$mode" "$data" < "$fixture/stdin"
    python3 "$root/scripts/verify-host-trace.py" "$fixture/$mode.trace" "$app"
)
run_host control "$fixture/data" | tee "$fixture/control.log"
run_host write "$fixture/data" | tee "$fixture/write.log"
run_host read "$fixture/data" | tee "$fixture/read.log"
python3 "$root/scripts/compare-host-fds.py" "$fixture/control.log" "$fixture/write.log" "$fixture/read.log"
cp -a "$fixture/data" "$fixture/bad-startup"
printf '\npginline_invalid_config_setting = 1\n' >> "$fixture/bad-startup/postgresql.conf"
run_host bad-startup "$fixture/bad-startup" | tee "$fixture/bad-startup.log"
python3 "$root/scripts/verify-aot-smoke.py" "$fixture"
echo "PASS: native-aot-installed-$PGINLINE_RID"
if [[ "${PGINLINE_REFERENCE_PARITY:-0}" == 1 ]]; then
    bash "$root/scripts/smoke-reference-postgres.sh" "$app" "$fixture"
else
    python3 "$root/scripts/smoke-installed-parity.py" "$fixture" "$PGINLINE_RID" native-aot -- "$app"
fi
