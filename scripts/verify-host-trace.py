"""Verify the Linux integration host did not create an external process."""
import json
import re
import sys
from pathlib import Path


def main():
    lines = Path(sys.argv[1]).read_text().splitlines()
    execs = [line for line in lines if re.search(r"\bexecve(?:at)?\(", line)]
    # New callers provide the exact executable, including self-contained AOT.
    # Preserve the historical dotnet-host check for old release scripts.
    if len(sys.argv) > 2:
        expected = json.dumps(str(Path(sys.argv[2]).resolve()))
        valid = len(execs) == 1 and f"execve({expected}," in execs[0]
    else:
        valid = len(execs) == 1 and "dotnet" in execs[0]
    if not valid:
        raise SystemExit(f"Unexpected executable calls: {execs}")
    for line in lines:
        if re.search(r"\b(?:fork|vfork)\(", line):
            raise SystemExit(f"Unexpected process creation: {line}")
        if re.search(r"\bclone(?:3)?\(", line) and "CLONE_THREAD" not in line:
            raise SystemExit(f"Unexpected non-thread clone: {line}")
    print("PASS: no-child-process")


if __name__ == "__main__":
    main()
