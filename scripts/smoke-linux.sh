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
trap 'status=$?; if [[ $status == 0 ]]; then rm -rf -- "$fixture/data" "$fixture/managed" "$fixture/host-control" "$fixture/host-write" "$fixture/host-read" "$fixture/bad-startup" "$fixture/fatal-data" "$fixture/native-bad-startup" "$fixture/abi-smoke"; else echo "Failure evidence: $fixture" >&2; fi' EXIT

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

# DIAGNOSTIC (S6 round 20 product investigation, REVERT with the bridge
# PGDIAG milestones + workflow env binding in ONE diagnostic commit):
# python supervisor (subreaper census + starttime-revalidated cleanup)
# around the direct-apphost gdb run. The supervisor heredoc below is
# written to a temp .py by the diagnostic branch and removed with the
# revert; python3 missing => PGDIAG-SUPERVISOR-MISSING + exit 1 (no
# fallback credit). Direct apphost + catch-signal delivery + pid
# cross-check from round 19 are unchanged; NO follow-fork settings;
# postmaster/ss untraced by gdb (milestones+reap bracket the child).
# PGDIAG-GDB-BLOCK-BEGIN
run_pgdiag_gdb() {
    local log_file="$1"; shift
    local timeout_secs="${PGDIAG_GDB_TIMEOUT_SECS:-1800}"
    if ! command -v python3 >/dev/null; then
        echo "PGDIAG-SUPERVISOR-MISSING python3 not found; refusing fallback"
        return 1
    fi
    if [[ "${PGDIAG_RUNNER:-strace}" == "strace" ]]; then
        if ! command -v strace >/dev/null; then
            echo "PGDIAG-STRACE-MISSING-FATAL strace not found in diagnostic mode; refusing uninstrumented fallback run" >&2
            return 125
        fi
    elif ! command -v gdb >/dev/null; then
        echo "PGDIAG-GDB-MISSING-FATAL gdb not found in diagnostic mode; refusing uninstrumented fallback run" >&2
        return 125
    fi
    local sup="${log_file}.supervisor.py"
    cat > "$sup" <<'PGDIAG_PY_EOF'
#!/usr/bin/env python3
# DIAGNOSTIC supervisor (S6 round 20, REVERT with the diagnostic commit):
# subreaper census + starttime-revalidated cleanup around a gdb run.
# Coverage window: descendants of this supervisor from spawn onward
# (subreaper adoption keeps orphans discoverable); a descendant that
# setsids AND whose record was never censused (forked, orphaned and
# reparented-to-init before the first 0.2s tick) can escape — stated.
import ctypes
import os
import re
import signal
import subprocess
import sys
import time

PR_SET_CHILD_SUBREAPER = 36


def read_stat(pid):
    try:
        with open("/proc/%d/stat" % pid, "rb") as fh:
            data = fh.read().decode()
    except OSError:
        return None
    rparen = data.rindex(")")
    fields = data[rparen + 2:].split()
    if len(fields) < 20:
        return None
    try:
        ppid = int(fields[1])
    except ValueError:
        return None
    return fields[0], ppid, fields[19]  # state, ppid, starttime(field22)


def read_cmdline(pid):
    try:
        with open("/proc/%d/cmdline" % pid, "rb") as fh:
            return fh.read(100).replace(b"\x00", b" ").decode(errors="replace")
    except OSError:
        return ""


def census():
    recs = {}
    for name in os.listdir("/proc"):
        if not name.isdigit():
            continue
        pid = int(name)
        got = read_stat(pid)
        if got is None:
            continue
        state, ppid, starttime = got
        recs[pid] = (starttime, ppid, read_cmdline(pid), state)
    return recs


def descendants(recs, root):
    kids = {}
    for pid, rec in recs.items():
        kids.setdefault(rec[1], []).append(pid)
    out, stack = [], list(kids.get(root, []))
    while stack:
        pid = stack.pop()
        out.append(pid)
        stack.extend(kids.get(pid, []))
    return out


def alive(pid, starttime):
    got = read_stat(pid)
    return got is not None and got[2] == starttime and got[0] != "Z"


def depth_of(pid, recs):
    depth, seen = 0, set()
    while pid in recs and recs[pid][1] in recs and pid not in seen:
        seen.add(pid)
        pid = recs[pid][1]
        depth += 1
    return depth


def reap_children():
    while True:
        try:
            pid, _ = os.waitpid(-1, os.WNOHANG)
        except ChildProcessError:
            return
        if pid <= 0:
            return



# pidfd signaling (round 21): a pidfd refers to the original process
# object; the kernel guarantees the fd cannot be redirected to a reused
# PID. Syscall numbers are identical on x86_64 and aarch64 (generic
# table): pidfd_open=434, pidfd_send_signal=424 (verified against
# /usr/include asm/unistd_64.h on x86_64; aarch64 uses the same generic
# numbers).
SYS_PIDFD_OPEN = {"x86_64": 434, "aarch64": 434}
SYS_PIDFD_SEND_SIGNAL = {"x86_64": 424, "aarch64": 424}
_libc = ctypes.CDLL("libc.so.6", use_errno=True)


def _arch():
    import platform
    return platform.machine()


def pidfd_open(pid):
    nr = SYS_PIDFD_OPEN.get(_arch())
    if nr is None:
        return -1
    fd = _libc.syscall(nr, pid, 0)
    return fd


def pidfd_send(fd, sig):
    return _libc.syscall(SYS_PIDFD_SEND_SIGNAL[_arch()], fd, sig, None, 0)


def signal_cleanup(records, gdb_pid, timed_out):
    """Signal recorded PIDs via pidfds bound to validated identities.

    Per PID: pidfd_open; failure => PGDIAG-SUPERVISOR-SKIP-DEAD (already
    gone). Fresh starttime must match the record or the fd is closed
    and PGDIAG-SUPERVISOR-SKIP-STALE printed (never signaled). Matched
    fds stay OPEN until death is confirmed; TERM then KILL go through
    pidfd_send_signal on those fds only (NO process-group signaling:
    a group signal would bypass per-PID validation). ESRCH on send
    means the process already exited via the fd identity => dead.
    Returns (signaled, skipped, survivors); survivors non-empty also
    prints PGDIAG-SUPERVISOR-UNCLEAN (cleanup hard-fails in main).
    """
    me = os.getpid()
    last = census()
    signaled, skipped, targets, fds = [], [], [], {}
    for pid in sorted(records, key=lambda p: -depth_of(p, last)):
        if pid == me:
            continue
        starttime = records[pid][0]
        fd = pidfd_open(pid)
        if fd < 0:
            print("PGDIAG-SUPERVISOR-SKIP-DEAD pid=%d" % pid, flush=True)
            continue
        got = read_stat(pid)
        if got is None or got[0] == "Z":
            os.close(fd)
            continue
        if got[2] != starttime:
            print("PGDIAG-SUPERVISOR-SKIP-STALE pid=%d recorded=%s actual=%s"
                  % (pid, starttime, got[2]), flush=True)
            skipped.append(pid)
            os.close(fd)
            continue
        fds[pid] = fd
        targets.append(pid)

    def send(pid, sig):
        rc = pidfd_send(fds[pid], sig)
        if rc != 0:
            err = ctypes.get_errno()
            if err == 3:  # ESRCH: exited via this fd identity
                print("PGDIAG-SUPERVISOR-ESRCH pid=%d sig=%d" % (pid, sig),
                      flush=True)
                return False
            print("PGDIAG-SUPERVISOR-SENDFAIL pid=%d sig=%d errno=%d"
                  % (pid, sig, err), flush=True)
            return False
        return True

    for pid in targets:
        if send(pid, signal.SIGTERM):
            signaled.append(pid)
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        reap_children()
        if not [p for p in targets if alive(p, records[p][0])]:
            break
        time.sleep(0.2)
    for pid in targets:
        if alive(pid, records[pid][0]):
            send(pid, signal.SIGKILL)
    reap_children()
    survivors = [p for p in targets if alive(p, records[p][0])]
    for fd in fds.values():
        try:
            os.close(fd)
        except OSError:
            pass
    if survivors:
        print("PGDIAG-SUPERVISOR-UNCLEAN survivors=%s" % survivors, flush=True)
    else:
        print("PGDIAG-SUPERVISOR-CLEAN signaled=%s skipped-stale=%s survivors=[]"
              % (signaled, skipped), flush=True)
    return signaled, skipped, survivors


def outcome_from_log(log_file, gdb_status, timed_out, runner="gdb"):
    if timed_out:
        print("PGDIAG-GDB-INFERIOR=timeout", flush=True)
        return 1
    if runner == "strace":
        # strace exit status mirrors the traced apphost (0 normal,
        # N exit code, 128+signal on signal death; verified locally).
        print("PGDIAG-STRACE-INFERIOR-STATUS=strace-exit=%s" % gdb_status, flush=True)
        if gdb_status == 0:
            print("PGDIAG-STRACE-INFERIOR=exited-normally", flush=True)
            return 0
        print("PGDIAG-STRACE-INFERIOR=strace-exit=%s" % gdb_status, flush=True)
        code = gdb_status if gdb_status > 0 else 1
        return code if code < 124 else 1
    try:
        text = open(log_file, encoding="utf-8", errors="replace").read()
    except OSError:
        text = ""
    lines = [ln for ln in text.splitlines() if "terminated with signal" in ln]
    if lines:
        print("PGDIAG-GDB-INFERIOR-STATUS=%s" % lines[-1], flush=True)
        print("PGDIAG-GDB-INFERIOR=%s" % lines[-1], flush=True)
        return 1
    # Catch-signal mode: gdb may exit via a later script error before
    # printing the termination line (observed arm64 cap2). A fired
    # SIGABRT catchpoint with captured frames is equivalent evidence.
    if "received signal SIGABRT" in text or (
        "Catchpoint 1 (signal SIGABRT)" in text and re.search(r"\n#0 ", text)
    ):
        print("PGDIAG-GDB-INFERIOR-STATUS=catchpoint-SIGABRT-bt-captured", flush=True)
        print("PGDIAG-GDB-INFERIOR=catchpoint-SIGABRT-bt-captured", flush=True)
        return 1
    if "received signal SIGSEGV" in text or "terminated with signal SIGSEGV" in text:
        print("PGDIAG-GDB-INFERIOR-STATUS=catchpoint-SIGSEGV", flush=True)
        print("PGDIAG-GDB-INFERIOR=catchpoint-SIGSEGV", flush=True)
        return 1
    if "exited normally" in text:
        print("PGDIAG-GDB-INFERIOR=exited-normally", flush=True)
        return 0
    codes = re.findall(r"exited with code (\d+)", text)
    if codes:
        print("PGDIAG-GDB-INFERIOR=exited-with-code %s" % codes[-1], flush=True)
        code = int(codes[-1], 10)
        return code if code < 124 else 1
    print("PGDIAG-GDB-FAILURE gdb-exit=%s no-inferior-termination-line" % gdb_status,
          flush=True)
    return 1



GDB_COMMANDS = """set pagination off
set print thread-events off
handle SIG32 nostop noprint pass
handle SIG33 nostop noprint pass
handle SIG34 nostop noprint pass
info inferiors
catch signal SIGABRT
commands
silent
thread apply all bt
info threads
info inferiors
signal SIGABRT
end
catch signal SIGSEGV
commands
silent
thread apply all bt
info threads
info inferiors
signal SIGSEGV
end
run
"""

def main(argv):
    t0 = time.monotonic()
    print("PGDIAG-TIME supervisor-start t+0.000s", flush=True)
    libc = ctypes.CDLL("libc.so.6", use_errno=True)
    libc.prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0)
    timeout_secs = float(argv[1])
    log_file = argv[2]
    cmd = argv[4:]  # argv[3] == "--"
    gdb_cmds = log_file + ".gdbcmds"
    with open(gdb_cmds, "w") as fh:
        fh.write(GDB_COMMANDS)
    records = {}
    timed_out = False
    runner = os.environ.get("PGDIAG_RUNNER", "gdb")
    strace_log = log_file + ".strace.log"
    with open(log_file, "wb") as log_fh:
        if runner == "strace":
            proc = subprocess.Popen(
                ["strace", "-f", "-e",
                 "trace=execve,kill,tgkill,tkill,rt_sigqueueinfo,rt_tgsigqueueinfo",
                 "-tt", "-yyyy", "-o", strace_log] + cmd,
                stdout=log_fh, stderr=subprocess.STDOUT,
                start_new_session=True)
            print("PGDIAG-STRACE-SPAWNED pid=%d trace-log=%s" % (proc.pid, strace_log),
                  flush=True)
        else:
            proc = subprocess.Popen(["gdb", "-batch", "-nx", "-x", gdb_cmds, "--args"] + cmd,
                                    stdout=log_fh, stderr=subprocess.STDOUT,
                                    start_new_session=True)
        gdb_pid = proc.pid
        deadline = time.monotonic() + timeout_secs
        while True:
            recs = census()
            for pid in descendants(recs, os.getpid()):
                records[pid] = recs[pid]
            if proc.poll() is not None:
                break
            if time.monotonic() >= deadline:
                timed_out = True
                break
            time.sleep(0.2)
        recs = census()
        for pid in descendants(recs, os.getpid()):
            records[pid] = recs[pid]
        exit_elapsed = time.monotonic() - t0
        print("PGDIAG-TIME gdb-exit t+%.3fs" % exit_elapsed, flush=True)
        if timed_out:
            print("PGDIAG-GDB-TIMEOUT after=%.3fs configured=%ss pgid=%d"
                  % (exit_elapsed, timeout_secs, gdb_pid), flush=True)
        print("PGDIAG-TIME cleanup-start t+%.3fs" % (time.monotonic() - t0),
              flush=True)
        _, _, survivors = signal_cleanup(records, gdb_pid, timed_out)
        print("PGDIAG-TIME cleanup-end t+%.3fs" % (time.monotonic() - t0),
              flush=True)
        try:
            gdb_status = proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            proc.kill()
            gdb_status = proc.wait(timeout=30)
    print("PGDIAG-GDB-END gdb-exit=%s timeout=%d runner=%s"
          % (gdb_status, 1 if timed_out else 0, runner), flush=True)
    code = outcome_from_log(log_file, gdb_status, timed_out, runner)
    if survivors:
        print("PGDIAG-SUPERVISOR-UNCLEAN-WRAPPER survivors=%s supervisor-exit=125"
              % survivors, flush=True)
        return 125
    return code


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
PGDIAG_PY_EOF
    python3 "$sup" "$timeout_secs" "$log_file" -- "$@"
    local sup_rc=$?
    cat "$log_file"
    return $sup_rc
}
# PGDIAG-GDB-BLOCK-END

if [[ "${PGINLINE_DIAG_ABORT_TRACE:-}" == "1" ]]; then
    echo "PGDIAG-STRACE-BEGIN diag-abort-trace direct-apphost runner=strace"
    export PGINLINE_DIAG_ABORT_TRACE=1
    echo "PGDIAG-ENV-CONFIRMED value=${PGINLINE_DIAG_ABORT_TRACE:-unset}"
    echo "PGDIAG-GDB-DIRECT-APPHOST coverlet-dropped=proven-unknown-option trx=result-trx"
    dotnet build "$root/tests/PgInline.IntegrationTests/PgInline.IntegrationTests.csproj" -c Release
    apphost="$root/tests/PgInline.IntegrationTests/bin/linux/Release/net11.0/PgInline.IntegrationTests"
    if [[ ! -x "$apphost" ]]; then
        echo "PGDIAG-GDB-FAILURE apphost missing: $apphost" >&2
        exit 1
    fi
    # DIAGNOSTIC (round 29): build the sender-side LD_PRELOAD shim and
    # preload it ONLY into the diagnostic invocation environment below
    # (runner + inferior inherit it; shim logs SIGRTMIN-family sends).
    shim_so="$fixture/pgdiag_shim.so"
    if ! cc -shared -fPIC -O2 -o "$shim_so" "$root/native/diag/pgdiag_tgkill_shim.c" -ldl; then
        echo "PGDIAG-SHIM-BUILD-FAIL cc failed building tgkill shim" >&2
        exit 1
    fi
    echo "PGDIAG-SHIM-BUILT path=$shim_so"
    set +e
    PGDIAG_RUNNER=strace LD_PRELOAD="$shim_so" PGINLINE_SPAWN_CHILD_PROTOTYPE=1 ISSUE98_BASELINE_TIMELINE_FILE="$fixture/issue98-baseline-timeline.log" \
        run_pgdiag_gdb "$fixture/pgdiag-gdb.log" \
        "$apphost" -result-trx PgInline.IntegrationTests.trx
    gdb_rc=$?
    set -e
    strace_log="$fixture/pgdiag-gdb.log.strace.log"
    if [[ -f "$strace_log" ]]; then
        strace_lines=$(wc -l < "$strace_log")
        echo "PGDIAG-STRACE-LINES total=$strace_lines path=$strace_log"
        cp "$strace_log" "$fixture/pgdiag-strace-full.log"
        echo "PGDIAG-STRACE-RETAINED path=$fixture/pgdiag-strace-full.log lines=$strace_lines"
        anchor_pid=$(grep -oE "PGDIAG-SPAWN-SIGINT-SENT pid=[0-9]+ tid=[0-9]+ a=[0-9]+" "$fixture/pgdiag-gdb.log" | tail -n 1 | grep -oE "a=[0-9]+$" | cut -d= -f2 || true)
        echo "PGDIAG-STRACE-LOG-BEGIN lines=$strace_lines anchor-pid=${anchor_pid:-none}"
        if [[ -n "${anchor_pid:-}" ]] && grep -q "kill($anchor_pid, SIGINT)" "$strace_log"; then
            echo "PGDIAG-STRACE-ANCHOR pid=$anchor_pid"
            grep -B5 -A50 "kill($anchor_pid, SIGINT)" "$strace_log" | head -n 80
            echo "PGDIAG-STRACE-ANCHOR-END"
        elif [[ "$strace_lines" -gt 200000 ]]; then
            echo "PGDIAG-STRACE-ANCHOR-MISSING pid=${anchor_pid:-none} showing-tail=200000"
            tail -n 200000 "$strace_log"
        else
            cat "$strace_log"
        fi
        echo "PGDIAG-STRACE-LOG-END"
    else
        echo "PGDIAG-STRACE-LOG-MISSING path=$strace_log" >&2
        exit 1
    fi
    inferior_pid=$(grep -m1 " execve(" "$strace_log" | awk '{print $1}' || true)
    if [[ -z "$inferior_pid" ]]; then
        inferior_pid=$(grep -oE "New process [0-9]+" "$fixture/pgdiag-gdb.log" | head -n 1 | grep -oE "[0-9]+$" || true)
    fi
    if [[ -z "$inferior_pid" ]]; then
        inferior_pid=$(grep -oE "\* 1 +process [0-9]+" "$fixture/pgdiag-gdb.log" | head -n 1 | grep -oE "[0-9]+" || true)
    fi
    init_pid=$(grep -oE "PGDIAG-INIT pid=[0-9]+" "$fixture/pgdiag-gdb.log" | head -n 1 | grep -oE "[0-9]+$" || true)
    if [[ -n "$inferior_pid" && "$inferior_pid" == "$init_pid" ]]; then
        echo "PGDIAG-STRACE-INFERIOR-MATCH pid=$inferior_pid"
    else
        echo "PGDIAG-STRACE-INFERIOR-MISMATCH inferior=${inferior_pid:-none} init=${init_pid:-none}" >&2
        exit 1
    fi
    if [[ $gdb_rc -eq 125 ]]; then
        echo "PGDIAG-DIAG-FAILURE rc=125 wrapper-exit=1 (source marker above: PGDIAG-STRACE-MISSING-FATAL, PGDIAG-GDB-MISSING-FATAL or PGDIAG-SUPERVISOR-UNCLEAN)" >&2
        exit 1
    fi
    if [[ $gdb_rc -ne 0 ]]; then
        exit "$gdb_rc"
    fi
    echo "PGDIAG-STRACE-NONDIED inferior-exit=0"
else
PGINLINE_SPAWN_CHILD_PROTOTYPE=1 ISSUE98_BASELINE_TIMELINE_FILE="$fixture/issue98-baseline-timeline.log" \
    dotnet test "$root/tests/PgInline.IntegrationTests/PgInline.IntegrationTests.csproj" -c Release \
    --report-xunit-trx --report-xunit-trx-filename PgInline.IntegrationTests.trx \
    -- --coverlet --coverlet-output-format cobertura --coverlet-file-prefix PgInline.IntegrationTests
fi
if [[ -f "$fixture/issue98-baseline-timeline.log" ]]; then
    cat "$fixture/issue98-baseline-timeline.log"
fi
echo "PASS: integration-tests"

echo "PASS: linux-native-rid"
