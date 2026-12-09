#!/usr/bin/env bash
# Actual native archive SQL in a disposable process. initdb is test setup only.
set -euo pipefail
[[ $# == 1 ]] || { echo "Usage: $0 macos-build-directory" >&2; exit 2; }
build="$(cd "$1" && pwd -P)"
bin="$build/pglite-rs/native/out/install/bin"
probe="$build/macos_engine_probe"
test -x "$probe"
export LC_ALL=C LANG=C TZ=UTC
fixture="$(mktemp -d "$build/macos-smoke.XXXXXX")"
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture"; else echo "macOS failure evidence: $fixture" >&2; fi' EXIT
data="$fixture/cluster data"
"$bin/initdb" --encoding=UTF8 --locale=C --locale-provider=libc --auth=trust \
    -U postgres -D "$data" > "$build/initdb.log" 2>&1 || { cat "$build/initdb.log"; exit 1; }
"$bin/pg_controldata" "$data" > "$build/initial-control.log"
id="$(sed -n 's/^Database system identifier:[[:space:]]*//p' "$build/initial-control.log")"
[[ "$id" =~ ^[0-9]+$ ]]
# initdb used the genuine standalone module. For the embedded probe
# only, move it away and use a non-executable locator at the exact
# PostgreSQL-resolved filename. A real dynamic load would now fail.
pkglib="$build/pglite-rs/native/out/install/lib/postgresql"
original="$build/plpgsql-standalone.dylib"
test -f "$pkglib/plpgsql.dylib"
mv "$pkglib/plpgsql.dylib" "$original"
trap 'status=$?; mv -f "$original" "$pkglib/plpgsql.dylib"; rm -f "$pkglib/pginline_unreviewed.dylib"; if [[ $status == 0 ]]; then rm -rf -- "$fixture"; else echo "macOS failure evidence: $fixture" >&2; fi' EXIT
printf 'PgInline static PL/pgSQL locator\n' > "$pkglib/plpgsql.dylib"
printf 'Unreviewed non-executable module locator\n' > "$pkglib/pginline_unreviewed.dylib"
chmod 0644 "$pkglib/plpgsql.dylib" "$pkglib/pginline_unreviewed.dylib"
for mode in write read; do
    host="$fixture/host-$mode"
    mkdir "$host"
    printf H > "$host/host-relative.txt"
    python3 - "$host" "$probe" "$mode" "$bin/postgres" "$data" "$id" <<'PY' 2>&1 | tee "$build/archive-$mode.log"
import subprocess
import sys
cwd, *args = sys.argv[1:]
subprocess.run(args, cwd=cwd, check=True, timeout=120)
PY
    grep -Fx 'PASS: macos-engine-same-process' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-private-paths' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-owned-file-resources' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-private-descriptor-io' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-static-plpgsql' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-private-environment-locale-argv' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-private-statement-timeout' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-owned-memory-and-process-state' "$build/archive-$mode.log"
    grep -Fx 'PASS: macos-engine-private-semaphores-and-process-services' "$build/archive-$mode.log"
    [[ "$(cat "$host/host-relative.txt")" == H ]]
    test ! -e "$host/PG_VERSION"
    test ! -e "$host/postmaster.pid"
    grep -Fx 'PASS: macos-engine-plpgsql-and-error-recovery' "$build/archive-$mode.log"
    test ! -e "$data/postmaster.pid"
    "$bin/pg_controldata" "$data" > "$build/control-$mode.log"
    grep -Eq '^Database cluster state:[[:space:]]*shut down[[:space:]]*$' "$build/control-$mode.log"
    [[ "$(sed -n 's/^Database system identifier:[[:space:]]*//p' "$build/control-$mode.log")" == "$id" ]]
done
grep -Fx 'PASS: macos-native-archive-write' "$build/archive-write.log"
grep -Fx 'PASS: macos-native-archive-reopen' "$build/archive-read.log"
echo "PASS: macos-native-archive-sql-persistence"
