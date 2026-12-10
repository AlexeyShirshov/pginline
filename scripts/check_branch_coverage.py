#!/usr/bin/env python3
"""Fail when Cobertura branch coverage is below the threshold (percent).

Usage: check_branch_coverage.py <cobertura.xml> <threshold-percent>
Exit code 1 means the branch-rate in the report is below the threshold.
"""
import sys
import xml.etree.ElementTree as ET


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print(__doc__)
        return 2
    path, threshold = argv[1], float(argv[2])
    rate = float(ET.parse(path).getroot().get("branch-rate")) * 100
    print(f"branch coverage: {rate:.2f}% (threshold {threshold:g}%)")
    return 0 if rate >= threshold else 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
