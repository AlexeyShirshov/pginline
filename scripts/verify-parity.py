"""Validate the pinned parity inventory and, optionally, real smoke evidence."""
import argparse
import json
from pathlib import Path


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--log", type=Path, help="Captured output of the real native smoke run")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = json.loads((root / "docs" / "parity-matrix.json").read_text())
    require(manifest["schema"] == 1, "Unsupported parity inventory schema")
    require(len(manifest["nextorm"]["revision"]) == 40, "Pin the Nextorm baseline")
    lock = (root / "native" / "upstream.lock").read_text()
    require(f'POSTGRES_REVISION={manifest["engine"]["sourceRevision"]}' in lock,
            "Parity engine revision disagrees with the build lock")
    require(f'POSTGRES_VERSION={manifest["engine"]["version"]}' in lock,
            "Parity engine version disagrees with the build lock")

    features = manifest["features"]
    ids = {feature["id"] for feature in features}
    require(len(ids) == len(features), "Duplicate feature IDs")
    markers = set()
    for feature in features:
        require(feature["status"] in manifest["statusDefinitions"], f'Unknown status: {feature["id"]}')
        require(feature["issues"] and all(link.startswith("https://github.com/")
                                          for link in feature["issues"]),
                f'Missing issue link: {feature["id"]}')
        if feature["status"] == "baseline":
            require(feature["markers"], f'Baseline has no executable check: {feature["id"]}')
            markers.update(feature["markers"])
        else:
            require(not feature["markers"], f'Unimplemented feature claims evidence: {feature["id"]}')

    for key in ("sourceInventory", "testInventory"):
        entries = manifest[key]
        require(entries and len({entry["path"] for entry in entries}) == len(entries),
                f"Empty or duplicate paths in {key}")
        for entry in entries:
            if key == "testInventory":
                require(entry["primaryArea"] in ids, f'Unknown test area: {entry["path"]}')
                require(entry["status"] == "unreviewed", "Do not claim Nextorm test parity yet")

    if args.log:
        lines = set(args.log.read_text().splitlines())
        missing = [marker for marker in sorted(markers) if f"PASS: {marker}" not in lines]
        require(not missing, f"Missing executed baseline evidence: {missing}")
        for phase in ("before", "active", "after-query", "closed"):
            require(any(line.startswith(f"AUDIT {phase} cwd=") for line in lines),
                    f"Missing host-state phase: {phase}")
        print(f"Verified {len(markers)} baseline smoke markers and host-state phases.")

    print(f"Parity inventory: {len(features)} capability areas, "
          f'{len(manifest["sourceInventory"])} source files, '
          f'{len(manifest["testInventory"])} candidate test files.')


if __name__ == "__main__":
    main()
