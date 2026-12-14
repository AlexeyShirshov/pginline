"""Assert real AOT runtime mode and managed regression evidence per process."""
from pathlib import Path
import sys

COMMON = {
    "native-aot-execution", "abi-probe", "engine-identity", "text-null-empty-results",
    "sql-error-recovery", "managed-diagnostic-lifetime", "typed-buffered-results",
    "extended-bind", "prepared-reuse", "prepared-invalidation", "extended-transaction-recovery",
    "scalar-codecs", "catalog-codecs", "complex-array-range", "complex-json-composite",
    "custom-codecs", "ordered-batch", "batch-rollback", "batch-guard-cancel", "procedure-results",
    "binary-copy-scalar", "copy-large-stream", "copy-text-csv", "copy-error-cancel",
    "vector-codecs-distance", "vector-hnsw-ivfflat-persistence", "extension-discovery",
    "transaction-savepoints", "transaction-state", "async-fifo-queued-cancel",
    "active-cancel-timeout", "streaming-large-results", "streaming-multiple-drain",
    "streaming-cancel", "cross-thread-serialization", "pending-disposal",
    "single-active-lifetime", "sequential-lifetimes", "host-state-probes", "host-isolation", "shutdown",
    "no-child-process", "pg17-version-gates",
}


def check(directory, mode, markers):
    lines = (directory / f"{mode}.log").read_text().splitlines()
    required = {f"PASS: {marker}" for marker in markers}
    required.add("EXECUTION_MODE=native-aot")
    missing = required - set(lines)
    if missing:
        raise SystemExit(f"Missing AOT {mode} evidence: {sorted(missing)}")


def main():
    directory = Path(sys.argv[1])
    check(directory, "control", {"native-aot-execution", "abi-probe", "warmed-host-control", "no-child-process"})
    check(directory, "write", COMMON | {"bootstrap-rejections", "bootstrap-in-process", "create-insert-select", "performance-baseline"})
    check(directory, "read", COMMON | {"persisted-row", "transaction-rollback"})
    check(directory, "bad-startup", {"native-aot-execution", "abi-probe", "startup-error-contained", "no-child-process"})
    print("PASS: native-aot-full-regression")


if __name__ == "__main__":
    main()
