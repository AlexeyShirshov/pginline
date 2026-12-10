"""Fast real dotnet-pack regression for nested and extensionless payload paths.

The synthetic payload is disposable and never published. The full native build,
release package verification and clean consumer smoke remain mandatory.
"""
from pathlib import Path
import subprocess
import tempfile
import zipfile


def main():
    root = Path(__file__).resolve().parents[1]
    fixtures = {
        "native/libpginline.so": b"native placeholder",
        "runtime/pginline-manifest.json": b"{}",
        "runtime/pginline-template.zip": b"seed placeholder",
        "runtime/lib/postgresql/plpgsql.so": b"module placeholder",
        "runtime/share/postgresql/postgres.bki": b"catalog",
        "runtime/share/postgresql/timezone/Etc/UTC": b"timezone",
        "notices/PgInline-LICENSE": b"project license",
        "notices/postgresql/src/backend/regex/COPYRIGHT": b"regex license",
        "notices/postgresql/src/timezone/README": b"timezone notice",
        "notices/postgresql/src/timezone/localtime.c": b"source notice",
        "THIRD-PARTY-NOTICES.txt": b"notices",
        "build-info.txt": b"provenance",
    }
    fixtures = {f"{rid}/{path}": rid.encode() + b":" + content
                for rid in ("linux-x64", "linux-arm64") for path, content in fixtures.items()}
    for path, content in list(fixtures.items()):
        if path.startswith("linux-x64/"):
            name = path.removeprefix("linux-x64/")
            name = name.replace("native/libpginline.so", "native/pginline_native.dll").replace("runtime/lib/postgresql/plpgsql.so", "runtime/lib/postgresql/plpgsql")
            fixtures["win-x64/" + name] = b"win-x64:" + content
    fixtures["win-x64/runtime/lib/postgresql/vector"] = b"static vector locator"
    for rid in ("osx-x64", "osx-arm64"):
        for path, content in list(fixtures.items()):
            if path.startswith("linux-x64/"):
                name = path.removeprefix("linux-x64/").replace("native/libpginline.so", "native/libpginline.dylib").replace("runtime/lib/postgresql/plpgsql.so", "runtime/lib/postgresql/plpgsql.dylib")
                fixtures[rid + "/" + name] = rid.encode() + b":" + content
        fixtures[rid + "/runtime/lib/postgresql/vector.dylib"] = b"static vector locator"
    fixtures["THIRD-PARTY-NOTICES.txt"] = b"combined notices"
    fixtures["build-info.txt"] = b"combined provenance"
    with tempfile.TemporaryDirectory(prefix="pginline-pack-layout-") as directory:
        temp = Path(directory)
        stage = temp / "stage"
        out = temp / "packages"
        for relative, content in fixtures.items():
            path = stage / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        subprocess.run([
            "dotnet", "pack", str(root / "src/PgInline/PgInline.csproj"),
            "-c", "Release", "-p:ContinuousIntegrationBuild=true",
            f"-p:PgInlinePackageRoot={stage}",
            "-p:PackageVersion=0.0.0-layout-test", "-p:Version=0.0.0-layout-test",
            "-o", str(out),
        ], cwd=root, check=True)
        packages = list(out.glob("*.nupkg"))
        if len(packages) != 1:
            raise SystemExit("Expected exactly one disposable layout-test package.")
        expected = {}
        for relative, content in fixtures.items():
            if "/" not in relative:
                target = relative
            else:
                rid, path = relative.split("/", 1)
                if path.startswith("runtime/"):
                    target = f"pginline-runtime/{rid}/" + path.removeprefix("runtime/")
                elif path.startswith("native/"):
                    target = f"runtimes/{rid}/" + path
                elif path.startswith("notices/"):
                    target = f"notices/{rid}/" + path.removeprefix("notices/")
                elif path == "build-info.txt":
                    target = f"notices/{rid}/build-info.txt"
                else:
                    continue
            expected[target] = content
        with zipfile.ZipFile(packages[0]) as package:
            names = package.namelist()
            # RID-specific publish flattens both assets into one output.
            native = "runtimes/win-x64/native/pginline_native.dll"
            managed = ["lib/net10.0/PgInline.dll", "lib/net11.0/PgInline.dll"]
            if native not in names or any(m not in names for m in managed) \
                    or any(Path(native).name.casefold() == Path(m).name.casefold() for m in managed):
                raise SystemExit("Windows native/managed publish filename conflict.")
            if len(names) != len(set(names)):
                raise SystemExit("Duplicate ZIP entries in layout-test package.")
            for target, content in expected.items():
                if target not in names or package.read(target) != content:
                    raise SystemExit(f"Incorrect package path or contents: {target}; entries: {names}")
            actual = {name for name in names
                      if name.startswith(("pginline-runtime/", "notices/", "runtimes/"))
                      and not name.endswith("/")}
            expected_payload = {name for name in expected
                                if name.startswith(("pginline-runtime/", "notices/", "runtimes/"))}
            if actual != expected_payload:
                raise SystemExit(f"Unexpected package layout: {sorted(actual ^ expected_payload)}")
        print("PASS: recursive multi-RID NuGet package layout")


if __name__ == "__main__":
    main()
