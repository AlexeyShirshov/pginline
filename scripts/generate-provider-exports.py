"""Generate the bounded provider PG export set from an nm dump of the scoped archive.

Step D (issue #91) mechanism, binding the step B2/C3 audit verdicts
(.pdca/issue-91/rv3/stepB-symbol-audit.md, stepC-symbol-audit.md): the
macOS provider dylib and the Windows provider DLL force-link the whole
rewritten PostgreSQL archive, but exported only the 13 PgInline ABI
symbols, so a consumer extension had no backend surface to link against.
This generator turns the deterministic `nm -g` dump of that scoped
archive (produced by the CI native build, kept as a build log) into the
additional export fragment: a Mach-O exported-symbols list fragment on
macOS, a PE .def fragment on Windows. The 13 ABI symbols keep their
existing export mechanisms (exports.txt / dllexport) and are never
duplicated in the fragment.

Selection rule (fixed here, see the step D ABI audit artifact): keep
defined global text/data symbols from the scoped archive dump, minus
- the 13 PgInline ABI symbols (separately exported, never duplicated);
- provider-internal symbols by prefix: `pginline_` (bridge, pathname
  redirect adapters, the static pgvector registry), `pgl_` (pglite host
  shims such as pgl_longjmp/pgl_exit/pgl_native_setitimer);
- toolchain import aliases by prefix: `__imp_`, `__mingw`;
- host/module-entry collisions by exact name: `main`, `_PG_init`,
  `Pg_magic_func`, `_start`, `start`, `dyld_stub_binder`;
- every symbol from bundled pgvector archive members (`pginline_vector_*`
  objects): those are the reviewed bundled extension's own entry points,
  not the PostgreSQL backend surface a consumer links against;
- names that are not plain C identifiers (Mach-O ABI variants, labels).

When `--intersect-with` dumps are given, the selection is additionally
intersected with the defined external symbols of those dumps. The macOS
build passes the probe executable's `nm -gU` dump: the archive dump also
lists hidden-visibility symbols (the PL/pgSQL module objects are built
with hidden visibility; only their PGDLLEXPORT entry points survive a
link), which `ld` will not export from the provider dylib even when
listed. The probe — force-linked from the same scoped archive — shows
the link-level exportable surface, and intersecting with it makes the
generated fragment match the linked provider exactly (live CI evidence:
macos-port-evidence-osx-x64, run 51131524576: 67 hidden plpgsql symbols
in the archive dump were absent from the dylib).

Output is deduplicated and sorted, so repeated CI builds over the same
pinned archive produce byte-identical fragments.
"""
import argparse
from pathlib import Path
import re


API_SYMBOLS = {
    "pginline_abi_version", "pginline_buffer_size", "pginline_free",
    "pginline_sync_directory", "pginline_prepare_seed", "pginline_open",
    "pginline_exchange", "pginline_exchange_controlled",
    "pginline_exchange_batch", "pginline_exchange_stream", "pginline_copy",
    "pginline_cancel", "pginline_close",
}
EXCLUDED_EXACT = API_SYMBOLS | {
    "main", "_PG_init", "Pg_magic_func", "_start", "start", "dyld_stub_binder",
}
EXCLUDED_PREFIXES = ("pginline_", "pgl_", "__imp_", "__mingw")
EXCLUDED_MEMBER_PREFIXES = ("pginline_vector_",)
# nm type letters for defined global symbols: text, data, bss, common,
# read-only/small data, and weak defined objects.
DEFINED_TYPES = set("TDBCSRGWV")
IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*\Z")


def member_name(header):
    text = header.strip()
    match = re.search(r"\(([^()]*)\)\s*$", text)
    if match:
        return match.group(1)
    return Path(text).name


def defined_names(dumps, macho):
    """Defined external symbol names (no exclusions) from nm dumps."""
    result = set()
    for dump in dumps:
        for line in dump.read_text(encoding="utf-8", errors="strict").splitlines():
            fields = line.split()
            if len(fields) >= 2 and len(fields[-2]) == 1 and fields[-2].isalpha():
                kind, name = fields[-2], fields[-1]
            elif len(fields) == 1 and not fields[0].endswith(":"):
                kind, name = "T", fields[0]
            else:
                continue
            if kind not in DEFINED_TYPES:
                continue
            if macho and name.startswith("_"):
                name = name[1:]
            result.add(name)
    return result


def selected(dumps, macho):
    result = set()
    for dump in dumps:
        member = None
        for line in dump.read_text(encoding="utf-8", errors="strict").splitlines():
            fields = line.split()
            if not fields:
                continue
            if len(fields) == 1 and fields[0].endswith(":"):
                member = member_name(fields[0][:-1])
                continue
            if len(fields) >= 2 and len(fields[-2]) == 1 and fields[-2].isalpha():
                kind, name = fields[-2], fields[-1]
            elif len(fields) == 1:
                # Bare names in minimal dumps count as defined text symbols.
                kind, name = "T", fields[0]
            else:
                continue
            if kind not in DEFINED_TYPES:
                continue
            if member is not None and member.startswith(EXCLUDED_MEMBER_PREFIXES):
                continue
            if macho:
                if not name.startswith("_"):
                    raise SystemExit(f"Unexpected Mach-O C symbol: {name}")
                name = name[1:]
            if name in EXCLUDED_EXACT or name.startswith(EXCLUDED_PREFIXES):
                continue
            if not IDENTIFIER.match(name):
                continue
            result.add(name)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--macho", action="store_true", help="Read Apple nm symbols and emit an exported-symbols list fragment")
    parser.add_argument("--format", choices=["plain", "macho-list", "def"],
                        help="Output format (default: macho-list with --macho, def otherwise)")
    parser.add_argument("--min-symbols", type=int, default=100,
                        help="Fail below this many selected symbols (default: 100)")
    parser.add_argument("--intersect-with", type=Path, action="append", default=[],
                        help="nm dump(s) whose defined external symbols bound the selection "
                             "(link-level exportable surface, e.g. the probe executable symtab)")
    parser.add_argument("destination", type=Path)
    parser.add_argument("inputs", nargs="+", type=Path,
                        help="nm dump text file(s) of the scoped provider archive")
    args = parser.parse_args()
    names = selected(args.inputs, args.macho)
    if args.intersect_with:
        names &= defined_names(args.intersect_with, args.macho)
    if len(names) < args.min_symbols:
        raise SystemExit(f"Provider PG export set implausibly small: {len(names)} symbols")
    fmt = args.format or ("macho-list" if args.macho else "def")
    if fmt == "macho-list":
        text = "".join(f"_{name}\n" for name in sorted(names))
    elif fmt == "def":
        text = ("; Generated by scripts/generate-provider-exports.py from the scoped "
                "archive nm dump; do not edit.\nEXPORTS\n"
                + "".join(f"    {name}\n" for name in sorted(names)))
    else:
        text = "".join(f"{name}\n" for name in sorted(names))
    args.destination.write_text(text, encoding="ascii", newline="\n")
    platform = "macos" if args.macho else "windows"
    print(f"PASS: provider-{platform}-exports ({len(names)} symbols)")


if __name__ == "__main__":
    main()
