#!/usr/bin/env bash
# Install the same immutable five-RID candidate on the actual Darwin runner.
# Ordinary JIT remains default; Native AOT is an independent publish/run gate.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[[ $# == 3 && "$(uname -s)" == Darwin ]] || { echo "Usage: $0 package-directory version separate-control-tool-directory" >&2; exit 2; }
packages="$(cd "$1" && pwd -P)"
version="$2"
control="$(cd "$3" && pwd -P)"
case "$(uname -m)" in
    arm64) rid=osx-arm64; arch=arm64 ;;
    x86_64) rid=osx-x64; arch=x86_64 ;;
    *) exit 1 ;;
esac
[[ "$(sysctl -in sysctl.proc_translated 2>/dev/null || true)" != 1 ]]
# The source runner built this read-only inspection utility from the exact
# same commit as the packaged engine. It is never copied into the app.
[[ "$(cat "$control/commit.txt")" == "$(git -C "$root" rev-parse HEAD)" ]]
[[ "$(cat "$control/rid.txt")" == "$rid" ]]
(cd "$control" && shasum -a 256 -c sha256.txt)
test -x "$control/bin/pg_controldata"
[[ "$(lipo -archs "$control/bin/pg_controldata")" == "$arch" ]]
[[ "$("$control/bin/pg_controldata" --version)" == "pg_controldata (PostgreSQL) 17.5" ]]
python3 "$root/scripts/verify-nuget-package.py" "$packages" "$version" --release
fixture="$(mktemp -d "${RUNNER_TEMP:-/tmp}/pginline-macos-consumer.XXXXXX")"
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture"; else echo "macOS installed-package evidence: $fixture" >&2; fi' EXIT
unset PGINLINE_NATIVE_PATH PGINLINE_RUNTIME_PATH PGINLINE_EXPERIMENTAL_WINDOWS
export PGINLINE_EXPECT_RID="$rid" NUGET_PACKAGES="$fixture/nuget-cache" \
    DOTNET_CLI_HOME="$fixture/dotnet-home" DOTNET_NOLOGO=true
mkdir -p "$fixture/consumer" "$fixture/unrelated working dir"
python3 - "$packages" "$version" "$fixture" "$rid" <<'PY'
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
source, version, root, rid = sys.argv[1:]
root = Path(root)
config = ET.Element("configuration")
sources = ET.SubElement(config, "packageSources")
ET.SubElement(sources, "clear")
ET.SubElement(sources, "add", key="candidate", value=source)
ET.SubElement(sources, "add", key="sdk", value="https://api.nuget.org/v3/index.json")
mapping = ET.SubElement(config, "packageSourceMapping")
ET.SubElement(ET.SubElement(mapping, "packageSource", key="candidate"), "package", pattern="PgInline")
sdk = ET.SubElement(mapping, "packageSource", key="sdk")
for pattern in ("Microsoft.NETCore.App.Runtime.*", "Microsoft.AspNetCore.App.Runtime.*",
                "Microsoft.NETCore.App.Host.*", "Microsoft.NETCore.App.Ref", "Microsoft.AspNetCore.App.Ref",
                "Microsoft.DotNet.ILCompiler", f"runtime.{rid}.Microsoft.DotNet.ILCompiler",
                "Microsoft.NET.ILLink.Tasks"):
    ET.SubElement(sdk, "package", pattern=pattern)
ET.ElementTree(config).write(root / "NuGet.Config", encoding="utf-8", xml_declaration=True)
project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
props = ET.SubElement(project, "PropertyGroup")
for key, value in {
    "OutputType": "Exe", "TargetFramework": "net10.0", "AssemblyName": "Consumer",
    "Nullable": "enable", "ImplicitUsings": "enable", "AllowUnsafeBlocks": "true",
    "TreatWarningsAsErrors": "true", "IsAotCompatible": "true", "NuGetAudit": "false"
}.items():
    ET.SubElement(props, key).text = value
ET.SubElement(ET.SubElement(project, "ItemGroup"), "PackageReference",
              Include="PgInline", Version=f"[{version}]")
ET.ElementTree(project).write(root / "consumer/Consumer.csproj", encoding="utf-8")
PY
cp "$root/tests/PgInline.MacOSSmoke/Program.cs" "$fixture/consumer/"
for file in ParameterSmoke BatchAndTypeSmoke LifecycleSmoke CopyVectorSmoke RegressionSmoke; do
    cp "$root/tests/PgInline.Smoke/$file.cs" "$fixture/consumer/"
done
cd "$fixture/consumer"
dotnet --info | tee "$fixture/sdk.log"
dotnet restore --configfile "$fixture/NuGet.Config" --packages "$NUGET_PACKAGES" -p:UseAppHost=false
dotnet build --no-restore -c Release -p:UseAppHost=false -o "$fixture/build"
dotnet publish --no-restore -c Release -p:UseAppHost=false -o "$fixture/portable"
dotnet restore --configfile "$fixture/NuGet.Config" --packages "$NUGET_PACKAGES" \
    -r "$rid" -p:SelfContained=false -p:UseAppHost=false
dotnet publish --no-restore -c Release -r "$rid" --self-contained false \
    -p:UseAppHost=false -o "$fixture/rid"
dotnet restore --configfile "$fixture/NuGet.Config" --packages "$NUGET_PACKAGES" \
    -r "$rid" -p:PublishAot=true -p:SelfContained=true
dotnet publish --no-restore -c Release -r "$rid" -p:PublishAot=true -p:SelfContained=true \
    -p:ILLinkTreatWarningsAsErrors=true -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false \
    -o "$fixture/aot" 2>&1 | tee "$fixture/aot-publish.log"
if grep -Eiq 'warning[[:space:]]+IL[0-9]+' "$fixture/aot-publish.log"; then
    echo "Native AOT or trimming warnings are not permitted" >&2; exit 1
fi
rids=(linux-x64 linux-arm64 win-x64 osx-x64 osx-arm64)
for kind in build portable; do
    for other in "${rids[@]}"; do
        name=libpginline.so
        if [[ "$other" == win-x64 ]]; then name=pginline_native.dll; fi
        if [[ "$other" == osx-* ]]; then name=libpginline.dylib; fi
        test -f "$fixture/$kind/runtimes/$other/native/$name"
        test -f "$fixture/$kind/pginline-runtime/$other/pginline-manifest.json"
    done
done
for kind in rid aot; do
    test -f "$fixture/$kind/libpginline.dylib"
    [[ "$(lipo -archs "$fixture/$kind/libpginline.dylib")" == "$arch" ]]
    codesign --verify --strict "$fixture/$kind/libpginline.dylib"
    for other in "${rids[@]}"; do
        if [[ "$other" != "$rid" ]]; then test ! -e "$fixture/$kind/pginline-runtime/$other"; fi
    done
done
test -x "$fixture/aot/Consumer"
[[ "$(lipo -archs "$fixture/aot/Consumer")" == "$arch" ]]
test ! -e "$fixture/aot/libcoreclr.dylib"
for kind in build portable rid aot; do
    test -f "$fixture/$kind/pginline-runtime/$rid/pginline-manifest.json"
    test -f "$fixture/$kind/pginline-runtime/$rid/pginline-template.zip"
    test -z "$(find "$fixture/$kind" -type f \( -name postgres -o -name initdb -o -name pg_ctl -o -name postgres.exe -o -name initdb.exe -o -name pg_ctl.exe -o -name pg_controldata -o -name pg_controldata.exe \) -print -quit)"
done
# No project reference or build-tree native path in the installed host.
# Each call is its own process, with an unrelated cwd.
run_host() (
    local kind="$1" mode="$2" data="$3" label="$4" execution=jit prefix=macos-managed-jit
    export PGINLINE_EXPECT_AOT=0
    cd "$fixture/unrelated working dir"
    if [[ "$kind" == aot ]]; then
        export PGINLINE_EXPECT_AOT=1
        execution=native-aot
        prefix=macos-managed-aot
        "$fixture/aot/Consumer" "$mode" "$data" 2>&1 | tee "$fixture/$label.log"
    else
        dotnet "$fixture/$kind/Consumer.dll" "$mode" "$data" 2>&1 | tee "$fixture/$label.log"
    fi
    grep -Fx "EXECUTION_MODE=$execution" "$fixture/$label.log"
    if [[ "$mode" == bad-startup ]]; then
        grep -Fx 'PASS: macos-managed-startup-error-contained' "$fixture/$label.log"
        exit 0
    fi
    for marker in macos-installed-managed-regressions macos-managed-static-pgvector \
        vector-codecs-distance vector-hnsw-ivfflat-persistence extension-discovery \
        extended-bind ordered-batch active-cancel-timeout binary-copy-scalar pg17-version-gates; do
        grep -Fx "PASS: $marker" "$fixture/$label.log"
    done
    for marker in same-pid sql-plpgsql server-statement-timeout command-cancellation host-isolation; do
        grep -Fx "PASS: $prefix-$marker" "$fixture/$label.log"
    done
    if [[ "$mode" == read ]]; then
        grep -Fx "PASS: $prefix-persisted-reopen" "$fixture/$label.log"
    else
        grep -Fx "PASS: $prefix-in-process-bootstrap" "$fixture/$label.log"
        grep -Fx 'PASS: performance-baseline' "$fixture/$label.log"
    fi
)
first="$fixture/данные 東京"
second="$fixture/second cluster"
run_host build write "$first" jit-write
run_host aot read "$first" aot-reopen
mkdir "$second"
run_host aot write-empty "$second" aot-write
run_host rid read "$second" rid-reopen
run_host portable read "$first" portable-reopen
a="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/jit-write.log")"
b="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/aot-reopen.log")"
c="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/aot-write.log")"
d="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/rid-reopen.log")"
e="$(sed -n 's/^SYSTEM_ID=//p' "$fixture/portable-reopen.log")"
[[ "$a" =~ ^[0-9]+$ && "$c" =~ ^[0-9]+$ && "$a" == "$b" && "$c" == "$d" && "$a" == "$e" && "$a" != "$c" ]]
cp -pR "$first" "$fixture/bad startup"
printf '\npginline_invalid_config_setting = 1\n' >> "$fixture/bad startup/postgresql.conf"
run_host aot bad-startup "$fixture/bad startup" aot-bad-startup
# Real SIGKILL in both directions. The original lock, control and WAL are
# not repaired by the supervisor. The third process verifies the new commit.
python3 "$root/scripts/smoke-macos-crash.py" "$(command -v dotnet)" \
    "$fixture/rid/Consumer.dll" "$control" "$fixture" \
    --installed-aot "$fixture/aot/Consumer" 2>&1 | tee "$fixture/cross-runtime-crash.log"
grep -Fx 'PASS: macos-installed-crash-jit-to-aot' "$fixture/cross-runtime-crash.log"
grep -Fx 'PASS: macos-installed-crash-aot-to-jit' "$fixture/cross-runtime-crash.log"
grep -Fx 'PASS: macos-installed-cross-runtime-crash-recovery' "$fixture/cross-runtime-crash.log"
python3 "$root/scripts/smoke-installed-parity.py" "$fixture" "$rid" jit -- \
    "$(command -v dotnet)" "$fixture/rid/Consumer.dll"
python3 "$root/scripts/smoke-installed-parity.py" "$fixture" "$rid" native-aot -- "$fixture/aot/Consumer"
if [[ -n "${RUNNER_TEMP:-}" ]]; then
    cp "$fixture/parity-jit.log" "$RUNNER_TEMP/installed-macos-parity-jit.log"
    cp "$fixture/parity-native-aot.log" "$RUNNER_TEMP/installed-macos-parity-aot.log"
fi
echo "PASS: installed-$rid-jit-aot"
