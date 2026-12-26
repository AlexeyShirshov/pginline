#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
source "$root/scripts/linux-rid.sh"
[[ "$(id -u)" != 0 ]] || {
    echo "Run the experiment as an unprivileged user (initdb cannot run as root)." >&2; exit 1;
}
for tool in dotnet strace python3 gcc; do
    command -v "$tool" >/dev/null || {
        echo "Missing smoke dependency: $tool" >&2; exit 1;
    }
done

mkdir -p "$root/artifacts"
if [[ $# == 0 ]]; then
    build="$(mktemp -d "$root/artifacts/native-source.XXXXXX")"
    bash "$root/scripts/build-native-linux.sh" "$build"
elif [[ $# == 1 ]]; then
    # Explicitly reuse a local source build for development. CI always builds fresh.
    build="$(realpath "$1")"
    test -f "$build/build-info.txt"
    grep -Fx "RID=$PGINLINE_RID" "$build/build-info.txt" >/dev/null
    while IFS= read -r pin; do grep -Fx "$pin" "$build/build-info.txt" >/dev/null; done < <(grep -E '^(PGLITE_RS_REVISION|POSTGRES_REVISION|POSTGRES_VERSION|PGVECTOR_REVISION|PGVECTOR_VERSION)=' "$root/native/upstream.lock")
    echo "PASS: source-build"
else
    echo "Usage: $0 [existing-source-build-directory]" >&2; exit 2
fi
runtime="$build/package/runtime"
test -f "$build/bridge/libpginline.so"
test -f "$runtime/pginline-template.zip"
test -f "$runtime/pginline-manifest.json"
echo "PASS: build-time-template"
python3 "$root/scripts/audit-bootstrap-source.py" "$build/pglite-rs/postgres-pglite"

fixture="$(mktemp -d "$root/artifacts/pginline-smoke.XXXXXX")"
# Keep the fixture/logs on failure for diagnosis. Remove test data after success.
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture/data" "$fixture/managed" "$fixture/host-control" "$fixture/host-write" "$fixture/host-read" "$fixture/bad-startup" "$fixture/fatal-data" "$fixture/native-bad-startup" "$fixture/abi-smoke" "$fixture/spawn-child-env-test"; else echo "Failure evidence: $fixture" >&2; fi' EXIT

## The cluster does NOT exist yet: the traced managed Open must initialize it.
## Build-time seed creation is separate from application execution.
test ! -e "$fixture/data"

export PGINLINE_NATIVE_PATH="$build/bridge/libpginline.so"
export PGINLINE_RUNTIME_PATH="$runtime"
dotnet build "$root/tests/PgInline.Smoke/PgInline.Smoke.csproj" \
    --configuration Release --output "$fixture/managed"

dotnet_exe="$(command -v dotnet)"
printf 'PgInline host stdin sentinel\n' > "$fixture/stdin"

run_host() (
    local mode="$1"
    mkdir "$fixture/host-$mode"
    cd "$fixture/host-$mode"
    # Run the already-built managed host directly, not dotnet run (which builds
    # and launches child processes). PostgreSQL and .NET must share a PID.
    strace -f -qq -e trace=process -o "$fixture/$mode.trace" \
        "$dotnet_exe" "$fixture/managed/PgInline.Smoke.dll" \
        "--$mode" "$fixture/data" < "$fixture/stdin"
    python3 "$root/scripts/verify-host-trace.py" "$fixture/$mode.trace"
)

run_host control | tee "$fixture/control.log"
run_host write | tee "$fixture/write.log"
run_host read | tee "$fixture/read.log"
python3 "$root/scripts/compare-host-fds.py" "$fixture/control.log" "$fixture/write.log" "$fixture/read.log"
echo "PASS: persistence-across-processes"

# Independent disposable copies, made only after normal engine shutdown.
cp -a "$fixture/data" "$fixture/bad-startup"
cp -a "$fixture/data" "$fixture/fatal-data"
cp -a "$fixture/data" "$fixture/native-bad-startup"
printf '\npginline_invalid_config_setting = 1\n' >> "$fixture/bad-startup/postgresql.conf"
printf '\npginline_invalid_config_setting = 1\n' >> "$fixture/native-bad-startup/postgresql.conf"
"$dotnet_exe" "$fixture/managed/PgInline.Smoke.dll" --bad-startup "$fixture/bad-startup"

gcc -std=c11 -Wall -Wextra -Werror -pthread -I "$root/native/include" \
    "$root/tests/native/abi_smoke.c" -L "$build/bridge" \
    -Wl,-rpath,"$build/bridge" -lpginline -o "$fixture/abi-smoke"
# Keep stdout a regular file, not a pipe: Linux epoll cannot monitor
# regular files. The embedded dummy port must use a worker-owned socket
# rather than the host's stdout. Retain the real ABI regression markers.
if ! "$fixture/abi-smoke" normal "$fixture/data" "$runtime" > "$fixture/abi-regular-stdout.log" 2>&1; then
    cat "$fixture/abi-regular-stdout.log" >&2
    exit 1
fi
cat "$fixture/abi-regular-stdout.log"
grep -Fx 'PASS: native-owned-buffers' "$fixture/abi-regular-stdout.log"
echo "PASS: linux-native-regular-stdout"
"$fixture/abi-smoke" fatal "$fixture/fatal-data" "$runtime"
"$fixture/abi-smoke" startup "$fixture/native-bad-startup" "$runtime"

gcc -std=c11 -Wall -Wextra -Werror -I "$root/native/src" \
    "$root/tests/native/spawn_child_env_test.c" -o "$fixture/spawn-child-env-test"
"$fixture/spawn-child-env-test"

# Issue #91 Linux CI wiring (F-A4-CIWIRE-04): build the test-only consumer
# extension fixture against the pinned headers of this same source build,
# linked against the staged provider, and point the integration tests at
# it. Without it ConsumerExtensionLiveTests fail closed on the unset
# PGINLINE_CONSUMER_FIXTURE_DIR (CI run 51127183776, linux-arm64).
consumer_fixture="$fixture/consumer-fixture"
bash "$root/tests/native/consumer_fixture/build-linux.sh" \
    "$build/pglite-rs/native/out/build/src/include" \
    "$build/pglite-rs/postgres-pglite/src/include" \
    "$build/bridge" "$consumer_fixture"
export PGINLINE_CONSUMER_FIXTURE_DIR="$consumer_fixture"

PGINLINE_SPAWN_CHILD_PROTOTYPE=1 ISSUE98_BASELINE_TIMELINE_FILE="$fixture/issue98-baseline-timeline.log" \
    dotnet test "$root/tests/PgInline.IntegrationTests/PgInline.IntegrationTests.csproj" -c Release \
    --report-xunit-trx --report-xunit-trx-filename PgInline.IntegrationTests.trx \
    -- --coverlet --coverlet-output-format cobertura --coverlet-file-prefix PgInline.IntegrationTests
if [[ -f "$fixture/issue98-baseline-timeline.log" ]]; then
    cat "$fixture/issue98-baseline-timeline.log"
fi
echo "PASS: integration-tests"

echo "PASS: linux-native-rid"
