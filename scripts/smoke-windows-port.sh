#!/usr/bin/env bash
# A native Windows test host exercises private file ownership and real
# PostgreSQL seed copies. initdb/postgres/pg_controldata are build/test tools
# only; this does not assert the unfinished in-process Windows provider.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[[ $# == 1 ]] || { echo "Usage: $0 windows-build-directory" >&2; exit 2; }
build="$(realpath "$1")"
app="$build/windows_port_smoke.exe"
bin="$build/pglite-rs/native/out/install/bin"
test -x "$app"
export PATH="$bin:$PATH"
export LC_ALL=C LANG=C TZ=UTC
fixture="$(mktemp -d "$build/port-smoke.XXXXXX")"
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture"; else echo "Windows port failure evidence: $fixture" >&2; fi' EXIT
mkdir -p "$fixture/host" "$fixture/other-host" "$fixture/engine/nested"
win_path() { cygpath -aw "$1"; }
(
    cd "$fixture/host"
    "$app" --files "$(win_path "$fixture/engine")" "$(win_path "$fixture/other-host")"
)
test -f "$fixture/engine/nested/after-host-cwd-change.txt"
test -f "$fixture/engine/nested/engine-fd.bin"
test ! -e "$fixture/host/after-host-cwd-change.txt"
test ! -e "$fixture/other-host/after-host-cwd-change.txt"
[[ "$(cat "$fixture/host/host-fd.bin")" == 'host!' ]]
[[ "$(cat "$fixture/host/host-handle.bin")" == 'host!' ]]
# The open/dup/close probe deliberately leaves a duplicate descriptor and a
# native handle pending; cleanup must release both, not the caller's files.
mv "$fixture/engine/nested/engine-fd.bin" "$fixture/engine/nested/engine-fd-moved.bin"
mv "$fixture/engine/nested/after-host-cwd-change.txt" "$fixture/engine/nested/after-moved.txt"

"$bin/initdb.exe" --encoding=UTF8 --locale=C --locale-provider=libc --auth=trust \
    -U postgres -D "$(win_path "$fixture/pristine")" > "$build/initdb.log" 2>&1
control_id() {
    local path="$1" evidence="$2"
    "$bin/pg_controldata.exe" "$(win_path "$path")" > "$evidence" 2>&1
    if grep -Eiq 'warning|error|invalid CRC' "$evidence"; then cat "$evidence" >&2; return 1; fi
    sed -n 's/^Database system identifier:[[:space:]]*//p' "$evidence" | tr -d '\r'
}
original="$(control_id "$fixture/pristine" "$build/original-control.log")"
[[ "$original" =~ ^[0-9]+$ ]]
original_hash="$(sha256sum "$fixture/pristine/global/pg_control" | awk '{print $1}')"
for name in 'seed copy A' 'seed copy B'; do
    cp -a "$fixture/pristine" "$fixture/$name"
    printf '1' > "$fixture/$name/.pginline-seed-copy"
    "$app" --prepare "$(win_path "$fixture/$name")"
    rm "$fixture/$name/.pginline-seed-copy"
done
first="$(control_id "$fixture/seed copy A" "$build/first-control.log")"
second="$(control_id "$fixture/seed copy B" "$build/second-control.log")"
[[ "$first" =~ ^[0-9]+$ && "$second" =~ ^[0-9]+$ ]]
[[ "$first" != "$second" && "$first" != "$original" && "$second" != "$original" ]]
echo "PASS: windows-independent-seed-identities"

# Prove the seed control/WAL rewrite is accepted by the exact matching
# PostgreSQL standalone backend, rather than merely reading changed bytes.
# This external executable is deliberately test-only and NOT the provider.
printf "CREATE TABLE port_probe(id int primary key);\n\nINSERT INTO port_probe VALUES(42);\n\n" |
    "$bin/postgres.exe" --single -j -D "$(win_path "$fixture/seed copy A")" postgres > "$build/seed-write.log" 2>&1
# -j uses two newlines as command delimiter; issue one command in a fresh
# standalone process below. Never interpret a SQL error as a successful test.
printf "SELECT 'PGINLINE_PORT_SQL_RESULT_' || (id + 1)::text AS probe FROM port_probe;\n\n" |
    "$bin/postgres.exe" --single -j -D "$(win_path "$fixture/seed copy A")" postgres > "$build/seed-read.log" 2>&1
grep -q 'PGINLINE_PORT_SQL_RESULT_43' "$build/seed-read.log"
if grep -Eiq '(^|[[:space:]])(ERROR|FATAL|PANIC):' "$build/seed-write.log" "$build/seed-read.log"; then
    cat "$build/seed-write.log" "$build/seed-read.log" >&2; exit 1
fi
echo "PASS: windows-seed-postgresql-roundtrip"

# Separately prove that the archive can execute actual PostgreSQL in the
# native test host. This is intentionally NOT host-state-safe PgInline.Open.
# Use the second independently prepared cluster.
archive="$build/windows_engine_probe.exe"
test -x "$archive"
# PostgreSQL's native path routines accept forward-slash Windows paths.
program="$(cygpath -am "$bin/postgres.exe")"
data="$(cygpath -am "$fixture/seed copy B")"
mkdir "$fixture/archive-host-write" "$fixture/archive-host-read"
for mode in write read; do
    printf H > "$fixture/archive-host-$mode/host-relative.txt"
    # Start in a host directory deliberately unrelated to the cluster. Both
    # the independent native thread and the SQL host verify relative host I/O.
    (
        cd "$fixture/archive-host-$mode"
        "$archive" "$mode" "$program" "$data" "$second"
    ) 2>&1 | tee "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-private-paths' "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-owned-file-resources' "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-private-environment-locale' "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-owned-kernel-handles' "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-owned-memory-views' "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-host-process-state' "$build/archive-$mode.log"
    grep -Fx 'PASS: windows-engine-private-statement-timeout' "$build/archive-$mode.log"
done
grep -Fx 'PASS: windows-native-archive-write' "$build/archive-write.log"
grep -Fx 'PASS: windows-native-archive-reopen' "$build/archive-read.log"
echo "PASS: windows-native-archive-sql"

# Failure modes use the actual DLL via its public ABI, in independent
# disposable hosts. Prepare all seeds before opening the provider.
failure="$build/bridge/windows_failure_probe.exe"
test -x "$failure"
for mode in startup fatal writer; do
    mkdir "$fixture/failure-host-$mode"
    cp -a "$fixture/pristine" "$fixture/failure-data-$mode"
    printf '1' > "$fixture/failure-data-$mode/.pginline-seed-copy"
    "$app" --prepare "$(win_path "$fixture/failure-data-$mode")"
    rm "$fixture/failure-data-$mode/.pginline-seed-copy"
    if [[ "$mode" == startup ]]; then
        printf '\npginline_invalid_config_setting = 1\n' >> "$fixture/failure-data-$mode/postgresql.conf"
    fi
    (
        cd "$fixture/failure-host-$mode"
        timeout 90s "$failure" "$mode" "$(cygpath -am "$fixture/failure-data-$mode")" "$(cygpath -am "$(dirname "$bin")")"
    ) 2>&1 | tee "$build/failure-$mode.log"
    [[ "$(cat "$fixture/failure-host-$mode/failure-host.txt")" == AB ]]
done
grep -Fx 'PASS: windows-dll-startup-resource-cleanup' "$build/failure-startup.log"
grep -Fx 'PASS: windows-dll-fatal-protocol-contained' "$build/failure-fatal.log"
grep -Fx 'PASS: windows-dll-callback-failure-contained' "$build/failure-writer.log"
echo "PASS: windows-native-dll-contained-failures"


cp -a "$fixture/pristine" "$fixture/reject"
"$app" --expect-rejected "$(win_path "$fixture/reject")"
[[ "$(sha256sum "$fixture/reject/global/pg_control" | awk '{print $1}')" == "$original_hash" ]]
printf '1' > "$fixture/reject/.pginline-seed-copy"
printf 'not a private seed' > "$fixture/reject/postmaster.pid"
"$app" --expect-rejected "$(win_path "$fixture/reject")"
[[ "$(sha256sum "$fixture/reject/global/pg_control" | awk '{print $1}')" == "$original_hash" ]]
rm "$fixture/reject/postmaster.pid"
# Corrupt the stored control-file CRC input. The original seed remains intact.
printf '\377\377\377\377' | dd of="$fixture/reject/global/pg_control" bs=1 count=4 conv=notrunc status=none
bad_hash="$(sha256sum "$fixture/reject/global/pg_control" | awk '{print $1}')"
"$app" --expect-rejected "$(win_path "$fixture/reject")"
[[ "$(sha256sum "$fixture/reject/global/pg_control" | awk '{print $1}')" == "$bad_hash" ]]
[[ "$(sha256sum "$fixture/pristine/global/pg_control" | awk '{print $1}')" == "$original_hash" ]]
echo "PASS: windows-port-foundation"
