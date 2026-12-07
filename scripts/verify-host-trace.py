"""Verify the Linux integration host did not create an external process."""
import re
import sys
from pathlib import Path


def main():
    lines = Path(sys.argv[1]).read_text().splitlines()
    execs = [line for line in lines if re.search(r"\bexecve(?:at)?\(", line)]
    if len(execs) != 1 or "dotnet" not in execs[0]:
        raise SystemExit(f"Unexpected executable calls: {execs}")
    for line in lines:
        if re.search(r"\b(?:fork|vfork)\(", line):
            raise SystemExit(f"Unexpected process creation: {line}")
        if re.search(r"\bclone(?:3)?\(", line) and "CLONE_THREAD" not in line:
            raise SystemExit(f"Unexpected non-thread clone: {line}")
    print("PASS: no-child-process")


if __name__ == "__main__":
    main()
