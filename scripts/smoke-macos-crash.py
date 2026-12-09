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


def execution_environment(kind):
    require(kind in ("jit", "native-aot"), "Unknown execution mode")
    return dict(os.environ, PGINLINE_EXPECT_AOT="1" if kind == "native-aot" else "0")


def check_execution(log, kind):
    require(field(log, "EXECUTION_MODE", r"(jit|native-aot)") == kind,
            f"Expected {kind} process")


def run_case(tool, evidence, writer, reader, verifier, runtime=None):
    """Each command is (argv, expected execution mode); no shell involved."""
    # Fresh random fixture even if a previous runner was interrupted.
    with tempfile.TemporaryDirectory(prefix="pginline-macos-crash-") as tmp:
        fixture = Path(tmp)
        data = fixture / "cluster data"
        host = fixture / "unrelated host cwd"
        host.mkdir()
        suffix = [str(runtime)] if runtime is not None else []
        write_log = evidence / "managed-crash-write.log"
        with write_log.open("w", encoding="utf-8") as output:
            child = subprocess.Popen(writer[0] + ["crash-write", str(data)] + suffix,
                                     cwd=host, env=execution_environment(writer[1]),
                                     stdout=output, stderr=subprocess.STDOUT)
            try:
                deadline = time.monotonic() + 120
                while True:
                    log = write_log.read_text(encoding="utf-8", errors="replace")
                    require(child.poll() is None, "Crash writer exited before its ready marker")
                    if "CRASH_READY=committed-and-uncommitted" in log.splitlines():
                        break
                    require(time.monotonic() < deadline, "Crash writer did not reach its ready marker")
                    time.sleep(0.05)
                check_execution(log, writer[1])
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
        for mode, marker, command in (
                ("crash-reopen", "PASS: macos-crash-wal-and-index-recovery", reader),
                ("crash-verify", "PASS: macos-crash-persisted-recovery", verifier)):
            path = evidence / ("managed-" + mode + ".log")
            with path.open("w", encoding="utf-8") as output:
                result = subprocess.run(command[0] + [mode, str(data)] + suffix,
                                        cwd=host, env=execution_environment(command[1]),
                                        stdout=output, stderr=subprocess.STDOUT, timeout=120)
            log = path.read_text(encoding="utf-8", errors="replace")
            print(log, end="")
            require(result.returncode == 0, f"{mode} failed with {result.returncode}")
            check_execution(log, command[1])
            require(field(log, "CRASH_SYSTEM_ID", r"(\d+)") == identity and marker in log.splitlines(),
                    f"{mode} did not verify the original cluster")
            after = control(tool, data, evidence / ("managed-" + mode + "-control.log"))
            require(control_value(after, "Database cluster state") == "shut down" and
                    control_value(after, "Database system identifier") == identity and not lock.exists(),
                    "Recovery did not shut down the original cluster cleanly")
        return identity


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dotnet")
    parser.add_argument("application", type=Path)
    parser.add_argument("runtime", type=Path,
                        help="Development runtime, or separate control-tool directory in installed mode")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--installed-aot", type=Path,
                        help="Run both cross-runtime crash directions against installed apps")
    args = parser.parse_args()
    app = args.application.resolve(strict=True)
    runtime = args.runtime.resolve(strict=True)
    evidence = args.evidence.resolve(strict=True)
    tool = runtime / "bin" / "pg_controldata"
    require(tool.is_file(), "Missing matching pg_controldata")
    os.environ["LC_ALL"] = "C"
    version = subprocess.check_output([str(tool), "--version"], text=True, timeout=30).strip()
    require(version == "pg_controldata (PostgreSQL) 17.5", "Wrong control inspection tool")
    jit = ([args.dotnet, str(app)], "jit")
    if args.installed_aot is None:
        require(os.environ.get("PGINLINE_NATIVE_PATH"), "Missing native development library path")
        run_case(tool, evidence, jit, jit, jit, runtime)
        print("PASS: macos-managed-crash-recovery")
        return

    # The control binary is separate CI evidence, never passed as a runtime
    # override. Both consumers must resolve only their own package assets.
    require(not any(name in os.environ for name in
                    ("PGINLINE_NATIVE_PATH", "PGINLINE_RUNTIME_PATH", "PGINLINE_EXPERIMENTAL_WINDOWS")),
            "Installed crash recovery must not use development overrides")
    aot_app = args.installed_aot.resolve(strict=True)
    require(aot_app.is_file() and os.access(aot_app, os.X_OK), "Missing Native AOT executable")
    aot = ([str(aot_app)], "native-aot")
    identities = set()
    for label, writer, reader in (("jit-to-aot", jit, aot), ("aot-to-jit", aot, jit)):
        directory = evidence / label
        directory.mkdir()
        identities.add(run_case(tool, directory, writer, reader, writer))
        print(f"PASS: macos-installed-crash-{label}")
    require(len(identities) == 2, "Independent crash fixtures share a system identifier")
    print("PASS: macos-installed-cross-runtime-crash-recovery")


if __name__ == "__main__":
    main()
