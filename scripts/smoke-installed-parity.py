"""Execute the same SQL fixture in a fresh installed-package host."""
import argparse
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("rid", choices=("linux-x64", "linux-arm64", "win-x64", "osx-x64", "osx-arm64"))
    parser.add_argument("mode", choices=("jit", "native-aot"))
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    command = args.command
    if command and command[0] == "--":
        command = command[1:]
    if not command:
        parser.error("Missing installed host command")
    if any(name in os.environ for name in
           ("PGINLINE_NATIVE_PATH", "PGINLINE_RUNTIME_PATH", "PGINLINE_EXPERIMENTAL_WINDOWS")):
        raise SystemExit("Reference parity cannot use development overrides")
    executable = shutil.which(command[0])
    if not executable:
        raise SystemExit(f"Missing executable: {command[0]}")
    command[0] = str(Path(executable).resolve(strict=True))
    evidence = args.evidence.resolve(strict=True)
    log = evidence / f"parity-{args.mode}.log"
    trace = evidence / f"parity-{args.mode}.trace"
    env = dict(os.environ, PGINLINE_EXPECT_RID=args.rid,
               PGINLINE_EXPECT_AOT="1" if args.mode == "native-aot" else "0")
    if args.rid == "win-x64":
        env["PGINLINE_EXPECT_PACKAGED"] = "1"
    with tempfile.TemporaryDirectory(prefix="pginline-reference-") as directory:
        fixture = Path(directory)
        host = fixture / "unrelated working dir"
        host.mkdir()
        argv = command + ["--reference-parity", str(fixture / "data"), str(ROOT / "tests/parity/pg17.sql")]
        if platform.system() == "Linux":
            argv = ["strace", "-f", "-qq", "-s", "4096", "-e", "trace=process,epoll_ctl", "-o", str(trace)] + argv
        with log.open("wb") as output:
            completed = subprocess.run(argv, cwd=host, env=env, stdout=output,
                                       stderr=subprocess.STDOUT, timeout=120)
        if completed.returncode:
            print(log.read_text(encoding="utf-8", errors="backslashreplace"))
            raise SystemExit(f"Installed reference host failed: {completed.returncode}")
        if platform.system() == "Linux":
            subprocess.run([sys.executable, str(ROOT / "scripts/verify-host-trace.py"),
                            str(trace), command[0]], check=True)
        subprocess.run([sys.executable, str(ROOT / "scripts/verify-reference-postgres.py"),
                        str(log), "--embedded", "--rid", args.rid, "--mode", args.mode], check=True)


if __name__ == "__main__":
    main()
