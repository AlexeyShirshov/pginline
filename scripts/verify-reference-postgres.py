"""Compare deterministic SQL results with a stock PostgreSQL 17.5 snapshot."""
import argparse
from decimal import Decimal
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SNAPSHOT = ROOT / "tests/parity/pg17.expected.jsonl"
RIDS = {"linux-x64", "linux-arm64", "win-x64", "osx-x64", "osx-arm64"}
EXPECTED = {"engine", "scalar-null-json", "aggregate", "unicode-uuid-bytea",
            "temporal", "array-range", "json-recordset", "cte-window", "join",
            "upsert", "update-returning", "savepoint", "sql-prepare", "sqlstates",
            "pg18-gates", "procedure", "final"}


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON property: {key}")
        result[key] = value
    return result


def invalid_constant(value):
    raise ValueError(f"Unexpected non-JSON number: {value}")


def load(lines):
    cases = {}
    for line in lines:
        value = json.loads(line, parse_int=Decimal, parse_float=Decimal,
                           parse_constant=invalid_constant, object_pairs_hook=unique_object)
        if not isinstance(value, list) or not value or not isinstance(value[0], str) or value[0] in cases:
            raise ValueError(f"Invalid or duplicate SQL reference case: {line}")
        cases[value[0]] = value[1:]
    if cases.keys() != EXPECTED:
        raise ValueError(f"Incomplete reference fixture: {sorted(cases.keys() ^ EXPECTED)}")
    return cases


def same(left, right):
    # JSON booleans must not compare equal to the numeric values 0 or 1.
    if type(left) is not type(right):
        return False
    if isinstance(left, list):
        return len(left) == len(right) and all(same(a, b) for a, b in zip(left, right))
    if isinstance(left, dict):
        return left.keys() == right.keys() and all(same(left[k], right[k]) for k in left)
    return left == right


def compare(expected, actual):
    for key in sorted(expected):
        if not same(expected[key], actual[key]):
            raise ValueError(f"PostgreSQL 17.5 parity mismatch {key}: {expected[key]!r} != {actual[key]!r}")


def verify_embedded(expected, lines, rid, mode):
    for prefix, value in (("PARITY_RID=", rid), ("PARITY_MODE=", mode)):
        if [line for line in lines if line.startswith(prefix)] != [prefix + value]:
            raise ValueError(f"Wrong or duplicate {prefix} evidence")
    if lines.count("PASS: embedded-reference-fixture") != 1:
        raise ValueError("Missing or duplicate successful embedded fixture marker")
    compare(expected, load(line.removeprefix("PARITY ") for line in lines if line.startswith("PARITY ")))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("result", type=Path)
    kind = parser.add_mutually_exclusive_group(required=True)
    kind.add_argument("--stock", action="store_true")
    kind.add_argument("--embedded", action="store_true")
    parser.add_argument("--rid", choices=sorted(RIDS))
    parser.add_argument("--mode", choices=("jit", "native-aot"))
    args = parser.parse_args()
    expected = load(SNAPSHOT.read_text(encoding="utf-8").splitlines())
    lines = args.result.read_text(encoding="utf-8").splitlines()
    try:
        if args.stock:
            compare(expected, load(lines))
            print("PASS: stock-postgresql17-snapshot")
        else:
            if not args.rid or not args.mode:
                parser.error("--embedded requires --rid and --mode")
            verify_embedded(expected, lines, args.rid, args.mode)
            print(f"PASS: stock-postgresql17-parity-{args.rid}-{args.mode}")
        print(f"Verified {len(expected)} deterministic SQL cases against stock PostgreSQL 17.5.")
    except ValueError as error:
        raise SystemExit(str(error)) from error


if __name__ == "__main__":
    main()
