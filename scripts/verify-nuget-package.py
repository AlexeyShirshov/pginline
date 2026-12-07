"""Check package identity, license metadata and the minimum release payload."""
import argparse
from pathlib import Path
import xml.etree.ElementTree as ET
import zipfile


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("version")
    parser.add_argument("--release", action="store_true")
    args = parser.parse_args()

    packages = list(args.directory.glob("*.nupkg"))
    require(len(packages) == 1, "Expected exactly one PgInline package.")
    with zipfile.ZipFile(packages[0]) as package:
        names = set(package.namelist())
        require(package.testzip() is None, "Package CRC verification failed.")
        manifests = [name for name in names if "/" not in name and name.endswith(".nuspec")]
        require(len(manifests) == 1, "Expected one NuGet manifest.")
        metadata = ET.fromstring(package.read(manifests[0])).find("{*}metadata")
        require(metadata is not None, "Missing package metadata.")
        require(metadata.findtext("{*}id") == "PgInline", "Unexpected package ID.")
        require(metadata.findtext("{*}version") == args.version, "Unexpected package version.")
        license_node = metadata.find("{*}license")
        require(license_node is not None and license_node.get("type") == "expression"
                and license_node.text == "MIT", "Expected MIT license metadata.")
        require("README.md" in names and "LICENSE" in names, "Missing README or LICENSE.")
        require("lib/net10.0/PgInline.dll" in names, "Missing managed provider assembly.")

        if args.release:
            # Until #21 supplies native assets and the audited redistribution
            # notices, this check intentionally prevents a managed-only release.
            require("runtimes/linux-x64/native/libpginline.so" in names,
                    "Publication blocked: missing Linux x64 native engine (see #21).")
            require("THIRD-PARTY-NOTICES.txt" in names,
                    "Publication blocked: missing third-party license notices (see #21).")

        print(f"Verified {packages[0].name} ({'release' if args.release else 'CI'} checks).")


if __name__ == "__main__":
    main()
