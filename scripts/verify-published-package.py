"""Verify the actual NuGet.org package content before closing a release milestone.

NuGet adds a repository signature to the archive. Compare every original file
by its decompressed content hash, excluding only the repository signature.
Do not treat --skip-duplicate or a successful push as proof of publication.
"""
import hashlib
from pathlib import Path
import re
import sys
import tempfile
import time
import urllib.error
import urllib.request
import zipfile


def inventory(path):
    with zipfile.ZipFile(path) as archive:
        entries = archive.infolist()
        if len({entry.filename for entry in entries}) != len(entries):
            raise SystemExit("Duplicate published package archive entries")
        result = {}
        for entry in entries:
            if entry.filename == ".signature.p7s" or entry.is_dir():
                continue
            with archive.open(entry) as stream:
                result[entry.filename] = hashlib.file_digest(stream, "sha256").hexdigest()
        return result


def main():
    directory = Path(sys.argv[1])
    version = sys.argv[2].lower()
    if not re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9a-z-]+(\.[0-9a-z-]+)*)?", version):
        raise SystemExit("Invalid release package version")
    candidates = list(directory.glob("*.nupkg"))
    if len(candidates) != 1:
        raise SystemExit("Expected one verified candidate package")
    expected = inventory(candidates[0])
    url = f"https://api.nuget.org/v3-flatcontainer/pginline/{version}/pginline.{version}.nupkg"
    # Allow bounded NuGet indexing delay. Do not send credentials.
    with tempfile.TemporaryDirectory() as tmp:
        target = Path(tmp) / "published.nupkg"
        deadline = time.monotonic() + 600
        while True:
            try:
                request = urllib.request.Request(url, headers={"User-Agent": "PgInline release verification"})
                with urllib.request.urlopen(request, timeout=30) as response, target.open("wb") as file:
                    size = 0
                    while chunk := response.read(1024 * 1024):
                        size += len(chunk)
                        if size > 256 * 1024 * 1024:
                            raise SystemExit("Published package exceeds size limit")
                        file.write(chunk)
                break
            except urllib.error.HTTPError as error:
                if error.code not in (404, 408, 429, 500, 502, 503, 504):
                    raise SystemExit(f"NuGet verification HTTP {error.code}") from error
                print(f"NuGet package not yet confirmed (HTTP {error.code})", flush=True)
            except (urllib.error.URLError, TimeoutError):
                print("NuGet package verification temporarily unavailable", flush=True)
            if time.monotonic() >= deadline:
                raise SystemExit("NuGet publication not verified; milestone remains open. Retry this verification job with the original artifact.")
            time.sleep(20)
        actual = inventory(target)
        if actual != expected:
            changed = sorted(name for name in set(actual) | set(expected) if actual.get(name) != expected.get(name))
            raise SystemExit("Published package differs from the verified artifact: " + ", ".join(changed[:30]))
        print(f"PASS: published NuGet package PgInline {version} matches the verified candidate contents")


if __name__ == "__main__":
    main()
