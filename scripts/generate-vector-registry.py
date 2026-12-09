"""Generate a private pgvector symbol registry from the exact compiled C objects.

The SQL-facing symbols must be paired with their PostgreSQL v1 finfo functions.
Do not register arbitrary public C functions or export them from pginline.dll.
The reviewed, pinned SQL scripts are preserved verbatim.
"""
import argparse
from pathlib import Path
import re
import subprocess


def defined(objects, macho=False):
    result = set()
    for path in objects:
        flags = ["-gU"] if macho else ["-g", "--defined-only"]
        output = subprocess.check_output(["nm", *flags, str(path)],
                                         text=True, errors="strict")
        for line in output.splitlines():
            fields = line.split()
            if len(fields) >= 3 and fields[-2] == "T":
                name = fields[-1]
                if macho:
                    if not name.startswith("_"):
                        raise SystemExit(f"Unexpected Mach-O C symbol: {name}")
                    name = name[1:]
                result.add(name)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--macho", action="store_true", help="Read Apple nm symbols")
    parser.add_argument("destination", type=Path)
    parser.add_argument("sql", type=Path)
    parser.add_argument("objects", nargs="+", type=Path)
    args = parser.parse_args()
    names = defined(args.objects, args.macho)
    if not {"pginline_vector_magic", "pginline_vector_init"} <= names:
        raise SystemExit("Missing renamed pgvector module magic/init")
    if {"Pg_magic_func", "_PG_init"} & names:
        raise SystemExit("Unrenamed pgvector module entry would collide with PL/pgSQL")
    functions = sorted(name[len("pg_finfo_"):] for name in names if name.startswith("pg_finfo_"))
    if len(functions) < 80 or not set(functions) <= names:
        raise SystemExit("Incomplete pgvector SQL function/finfo symbol pairs")
    for name in functions:
        if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name):
            raise SystemExit(f"Unexpected pgvector symbol {name}")
    # Verify the base extension installation script can resolve every C
    # function it declares. Explicit AS aliases are used instead of SQL
    # function names when present; other LANGUAGE SQL functions are ignored.
    sql = args.sql.read_text(encoding="utf-8")
    declarations = re.findall(
        r"CREATE\s+(?:OR\s+REPLACE\s+)?FUNCTION\s+([A-Za-z_][A-Za-z0-9_]*)\s*\([^;]*?"
        r"\bAS\s+'MODULE_PATHNAME'(?:\s*,\s*'([A-Za-z_][A-Za-z0-9_]*)')?",
        sql, re.I | re.S)
    required = {alias or name for name, alias in declarations}
    if len(required) < 80 or not required <= set(functions):
        raise SystemExit(f"pgvector installation SQL unresolved: {sorted(required - set(functions))}")
    code = [
        "/* Generated from compiled pinned pgvector objects; not a public API. */",
        '#include "postgres.h"',
        '#include "fmgr.h"',
        "#include <string.h>",
        "extern const Pg_magic_struct *pginline_vector_magic(void);",
        "extern void pginline_vector_init(void);",
    ]
    for name in functions:
        code += [f"extern Datum {name}(PG_FUNCTION_ARGS);",
                 f"extern const Pg_finfo_record *pg_finfo_{name}(void);"]
    code += [
        "typedef struct { const char *name; void *address; } vector_symbol;",
        "static const vector_symbol symbols[] = {",
        '    {"Pg_magic_func", (void *)pginline_vector_magic},',
        '    {"_PG_init", (void *)pginline_vector_init},',
    ]
    for name in functions:
        code += [f'    {{"{name}", (void *){name}}},',
                 f'    {{"pg_finfo_{name}", (void *)pg_finfo_{name}}},']
    code += [
        "};",
        "void *pginline_vector_symbol(const char *name)",
        "{",
        "    for (size_t i = 0; i < sizeof(symbols)/sizeof(symbols[0]); ++i)",
        "        if (!strcmp(symbols[i].name, name)) return symbols[i].address;",
        "    return NULL;",
        "}",
    ]
    args.destination.write_text("\n".join(code) + "\n", encoding="ascii")
    platform = "macos" if args.macho else "windows"
    print(f"PASS: {platform}-pgvector-static-symbols ({len(functions)} SQL function pairs; {len(required)} installation functions)")


if __name__ == "__main__":
    main()
