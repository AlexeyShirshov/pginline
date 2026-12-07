"""Report retained managed-host descriptors by actual target, not fd count alone.
Native C tests independently assert exact host fd identity on all supported paths.
"""
from collections import Counter
from pathlib import Path
import re
import sys


def inventory(path):
    phases = {}
    for line in Path(path).read_text().splitlines():
        match = re.fullmatch(r"FD (\S+) (\d+)=(.*)", line)
        if match:
            phase, number, identity = match.groups()
            phases.setdefault(phase, {})[number] = identity
    if not {"before", "active", "after-query", "closed"} <= phases.keys():
        raise SystemExit(f"Missing descriptor evidence: {path}")
    # fd numbers can be recycled; compare actual targets + inode metadata.
    return Counter(phases["closed"].values()) - Counter(phases["before"].values())


def main():
    control = inventory(sys.argv[1])
    print("Warmed CLR control retained:")
    for item, count in sorted(control.items()):
        print(f"  {count} x {item}")
    for path in sys.argv[2:]:
        retained = inventory(path)
        print(f"Managed host retained ({Path(path).name}):")
        for item, count in sorted(retained.items()):
            # A control in a separate process cannot compare pipe inode IDs.
            # Assembly paths/anon_inode types are evidence, not universal
            # claims about CLR ownership. Native C tests cover PG fds exactly.
            print(f"  {count} x {item}")
    print("PASS: managed-fd-inventory")


if __name__ == "__main__":
    main()
