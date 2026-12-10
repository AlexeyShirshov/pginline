"""Route selected external path calls in one private Windows COFF archive.

Do not modify any installed PostgreSQL program, host executable, DLL IAT or
globally defined backend functions. Preserve the original archive as evidence.
The first port increment does not claim this is an exhaustive import audit.
"""
import argparse
from pathlib import Path
import subprocess


def symbols(path, which):
    output = subprocess.check_output(["nm", "-g", which, str(path)], text=True, errors="replace")
    result = set()
    for line in output.splitlines():
        fields = line.split()
        if len(fields) >= 2 and len(fields[-2]) == 1:
            result.add(fields[-1])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("adapter", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("mapping", type=Path)
    args = parser.parse_args()
    defined = symbols(args.archive, "--defined-only")
    undefined = symbols(args.archive, "--undefined-only")
    adapter = symbols(args.adapter, "--defined-only")
    # The private archive must not contain PostgreSQL's process-global
    # environment setter implementation. The adapter provides the exact
    # three replacements as ordinary C symbols.
    env_names = {"pgwin32_putenv", "pgwin32_setenv", "pgwin32_unsetenv"}
    if env_names & defined or not env_names <= adapter:
        raise SystemExit("Unsafe Windows environment object or missing private replacements")
    forbidden = {"pgwin32_signal_initialize", "pg_queue_signal",
                 "pgwin32_create_signal_listener", "pgkill", "pgl_native_setitimer"}
    if forbidden & defined:
        raise SystemExit(f"Unsafe original Windows signal/timer functions: {sorted(forbidden & defined)}")
    # The new DIR values are private wide iterators, not CRT DIR objects.
    # Audit the exact archive: fail rather than let an unsupported operation
    # interpret our opaque DIR using the wrong CRT layout.
    unsupported_dir = {"rewinddir", "telldir", "seekdir"}
    unhandled_dir = {name for name in undefined - defined
                     if name.removeprefix("__imp_") in unsupported_dir}
    if unhandled_dir:
        raise SystemExit(f"Unsupported private DIR operations: {sorted(unhandled_dir)}")
    # The C adapter's explicitly exported replacements are the allowlist.
    prefix = "pginline_redirect_"
    replacements = {name.removeprefix(prefix): name for name in adapter if name.startswith(prefix)}
    selected = {name: replacements[name] for name in sorted(undefined - defined) if name in replacements}
    # Fail closed if the backend no longer routes chdir/getcwd or its primary
    # open operation through our selected external symbols.
    def has(*names):
        return any(name in selected or "__imp_" + name in selected for name in names)
    for group in (("chdir", "_chdir", "SetCurrentDirectoryA"),
                  ("getcwd", "_getcwd", "GetCurrentDirectoryA"),
                  ("CreateFileA",),
                  ("GetFileAttributesA", "GetFileAttributesExA"),
                  ("CloseHandle",), ("_open_osfhandle",), ("close", "_close"),
                  ("fdopen", "_fdopen"), ("fclose",), ("opendir",), ("readdir",), ("closedir",), ("getenv",)):
        if not has(*group):
            raise SystemExit(f"Required Windows archive path reference missing: {group}")
    for group in (("CreateEventA",), ("CreateSemaphoreA",), ("CreateFileMappingA",), ("OpenFileMappingA",),
                  ("MapViewOfFile",), ("MapViewOfFileEx",), ("UnmapViewOfFile",),
                  ("VirtualAlloc",), ("VirtualAllocEx",), ("VirtualFree",),
                  ("SetErrorMode",), ("SetUnhandledExceptionFilter",),
                  ("CreateProcessA",), ("TerminateProcess",), ("system",)):
        if not has(*group):
            raise SystemExit(f"Required Windows kernel/host-state redirect missing: {group}")
    if not selected:
        raise SystemExit("No Windows path references selected")
    args.mapping.write_text("".join(f"{old} {new}\n" for old, new in selected.items()), encoding="ascii")
    subprocess.run(["objcopy", f"--redefine-syms={args.mapping}", str(args.archive), str(args.destination)], check=True)
    subprocess.run(["ranlib", str(args.destination)], check=True)
    after = symbols(args.destination, "--undefined-only")
    if selected.keys() & after or not set(selected.values()) <= after:
        raise SystemExit("Archive path redirect symbol audit failed")
    args.mapping.with_name("archive-external-symbols.log").write_text(
        "".join(name + "\n" for name in sorted(undefined - defined)), encoding="ascii", errors="backslashreplace")
    # Keep the unhandled path-looking imports as review evidence. They are
    # not a claim of coverage; later ports must account for all of them.
    import re
    review = sorted(name for name in undefined - defined - selected.keys()
                    if re.search(r"file|directory|dirent|cwd|chdir|findfirst|findnext|path|stat|unlink|rename|fopen|mkdir|rmdir|utime", name, re.I))
    args.mapping.with_name("unreviewed-path-symbols.log").write_text(
        "".join(name + "\n" for name in review), encoding="ascii", errors="backslashreplace")
    print(f"Routed {len(selected)} actual archive external path references.")
    print("PASS: windows-archive-path-routing")


if __name__ == "__main__":
    main()
