#!/usr/bin/env python3
"""Kill only the disposable test writer, then reopen its actual WAL.

The runner never edits pg_control, postmaster.pid or WAL. It uses
pg_controldata solely for independent read-only evidence.
"""
import argparse
import os
from pathlib import Path
import re
import signal
import subprocess
import tempfile
import time


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def field(log, name, pattern):
    matches = re.findall(r"^" + re.escape(name) + r"=" + pattern + r"$", log, re.M)
    require(len(matches) == 1, f"Expected exactly one {name}: {matches!r}")
    return matches[0]


def control(tool, data, destination):
    result = subprocess.run([str(tool), str(data)], check=True, text=True,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=30)
    destination.write_text(result.stdout, encoding="utf-8")
    return result.stdout


def control_value(log, name):
    match = re.search(r"^" + re.escape(name) + r":\s*([^\r\n]+)$", log, re.M)
    require(match is not None, f"Missing control field {name}")
    return match.group(1).strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dotnet")
    parser.add_argument("application", type=Path)
    parser.add_argument("runtime", type=Path)
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    app = args.application.resolve(strict=True)
    runtime = args.runtime.resolve(strict=True)
    evidence = args.evidence.resolve(strict=True)
    tool = runtime / "bin" / "pg_controldata"
    require(tool.is_file(), "Missing matching pg_controldata")
    require(os.environ.get("PGINLINE_NATIVE_PATH"), "Missing native development library path")
    # Fresh random fixture even if a previous runner was interrupted.
    with tempfile.TemporaryDirectory(prefix="pginline-macos-crash-") as tmp:
        fixture = Path(tmp)
        data = fixture / "cluster data"
        host = fixture / "unrelated host cwd"
        host.mkdir()
        command = [args.dotnet, str(app)]
        write_log = evidence / "managed-crash-write.log"
        with write_log.open("w", encoding="utf-8") as output:
            child = subprocess.Popen(command + ["crash-write", str(data), str(runtime)],
                                     cwd=host, stdout=output, stderr=subprocess.STDOUT)
            try:
                deadline = time.monotonic() + 120
                while True:
                    log = write_log.read_text(encoding="utf-8", errors="replace")
                    require(child.poll() is None, "Crash writer exited before its ready marker")
                    if "CRASH_READY=committed-and-uncommitted" in log.splitlines():
                        break
                    require(time.monotonic() < deadline, "Crash writer did not reach its ready marker")
                    time.sleep(0.05)
                identity = field(log, "CRASH_SYSTEM_ID", r"(\d+)")
                checkpoint = field(log, "CRASH_CHECKPOINT", r"([0-9A-F]+/[0-9A-F]+)")
                pid = int(field(log, "CRASH_HOST_PID", r"(\d+)"))
                require(pid == child.pid and child.poll() is None, "Unexpected crash writer identity")
                # Standalone/embedded PostgreSQL records a negative PID in
                # postmaster.pid; validate the absolute owner PID.
                lock = data / "postmaster.pid"
                require(lock.is_file() and abs(int(lock.read_text().splitlines()[0])) == pid,
                        "The writer does not own the cluster lock")
                child.kill()
                require(child.wait(timeout=15) == -signal.SIGKILL,
                        "Expected SIGKILL, not a normal shutdown")
            finally:
                if child.poll() is None:
                    child.kill()
                    child.wait(timeout=15)
        print(write_log.read_text(encoding="utf-8", errors="replace"), end="")
        before = control(tool, data, evidence / "managed-crash-unclean-control.log")
        require(control_value(before, "Database cluster state") == "in production",
                "Expected an unclean running cluster, not a graceful shutdown")
        require(control_value(before, "Database system identifier") == identity and
                control_value(before, "Latest checkpoint location") == checkpoint,
                "Cluster identity or checkpoint changed before recovery")
        require(lock.is_file(), "Stale lock disappeared despite abrupt termination")
        for mode, marker in (
                ("crash-reopen", "PASS: macos-crash-wal-and-index-recovery"),
                ("crash-verify", "PASS: macos-crash-persisted-recovery")):
            path = evidence / ("managed-" + mode + ".log")
            with path.open("w", encoding="utf-8") as output:
                result = subprocess.run(command + [mode, str(data), str(runtime)],
                                        cwd=host, stdout=output, stderr=subprocess.STDOUT, timeout=120)
            log = path.read_text(encoding="utf-8", errors="replace")
            print(log, end="")
            require(result.returncode == 0, f"{mode} failed with {result.returncode}")
            require(field(log, "CRASH_SYSTEM_ID", r"(\d+)") == identity and marker in log.splitlines(),
                    f"{mode} did not verify the original cluster")
            after = control(tool, data, evidence / ("managed-" + mode + "-control.log"))
            require(control_value(after, "Database cluster state") == "shut down" and
                    control_value(after, "Database system identifier") == identity and not lock.exists(),
                    "Recovery did not shut down the original cluster cleanly")
        print("PASS: macos-managed-crash-recovery")


if __name__ == "__main__":
    main()
