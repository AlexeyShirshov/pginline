#!/usr/bin/env bash
# Use the toolchain already present on the hosted macOS image. In particular,
# do not let Homebrew build LLVM or its dependencies from source on Intel.
set -euo pipefail
[[ "$(uname -s)" == Darwin ]] || { echo "Darwin runner required" >&2; exit 1; }
: "${GITHUB_PATH:?GITHUB_PATH is required}" "${GITHUB_ENV:?GITHUB_ENV is required}"
export HOMEBREW_NO_AUTO_UPDATE=1
export LC_ALL=C
prefix="$(brew --prefix)"
# Use already installed modern parser tools when available. The pinned
# PostgreSQL 17.5 configure also accepts Apple's Bison 2.3 and Flex 2.5.35+.
for tool in bison flex; do
    if [[ -x "$prefix/opt/$tool/bin/$tool" ]]; then
        export PATH="$prefix/opt/$tool/bin:$PATH"
        printf '%s\n' "$prefix/opt/$tool/bin" >> "$GITHUB_PATH"
    fi
done
# Check the actual versions rather than trusting a runner-image description.
python3 - <<'PY'
import re
import subprocess
for tool, minimum in (("bison", (2, 3, 0)), ("flex", (2, 5, 35))):
    version = subprocess.check_output([tool, "--version"], text=True).splitlines()[0]
    match = re.search(r"(\d+)\.(\d+)(?:\.(\d+))?", version)
    if not match:
        raise SystemExit(f"Cannot determine {tool} version: {version}")
    parts = tuple(int(x or 0) for x in match.groups())
    if parts < minimum:
        raise SystemExit(f"{tool} is below the pinned PostgreSQL minimum: {version}")
    print(version, flush=True)
PY

# LLVM 18.1.8 is preinstalled as llvm@18 on both macOS 15 runner images.
# Check that it can actually rename external references in Mach-O archives;
# a version string or a generic objcopy in PATH alone does not prove support.
fixture="$(mktemp -d "${RUNNER_TEMP:-/tmp}/pginline-toolchain.XXXXXX")"
trap 'rm -rf -- "$fixture"' EXIT
cat > "$fixture/probe.c" <<'C'
extern int pginline_probe_original(void);
int pginline_probe_caller(void) { return pginline_probe_original(); }
C
clang -c "$fixture/probe.c" -o "$fixture/probe.o"
libtool -static -o "$fixture/before.a" "$fixture/probe.o"
printf '%s\n' '_pginline_probe_original _pginline_probe_replacement' > "$fixture/rename.txt"
candidates=("$prefix/opt/llvm@18/bin/llvm-objcopy")
if [[ -n "${LLVM_OBJCOPY:-}" ]]; then candidates+=("$LLVM_OBJCOPY"); fi
if command -v llvm-objcopy >/dev/null 2>&1; then candidates+=("$(command -v llvm-objcopy)"); fi
if xcrun --find llvm-objcopy >/dev/null 2>&1; then candidates+=("$(xcrun --find llvm-objcopy)"); fi
# Only local, already installed LLVM installations. No package downloads,
# source compilation or upgrades. Keep Apple clang as the compiler.
for candidate in "$prefix"/opt/llvm@*/bin/llvm-objcopy "$prefix/opt/llvm/bin/llvm-objcopy"; do
    if [[ -x "$candidate" ]]; then candidates+=("$candidate"); fi
done
for candidate in "${candidates[@]}"; do
    [[ -x "$candidate" ]] || continue
    echo "Checking installed Mach-O objcopy: $candidate"
    rm -f "$fixture/after.a"
    if "$candidate" --version && \
       "$candidate" --redefine-syms="$fixture/rename.txt" "$fixture/before.a" "$fixture/after.a" && \
       ranlib "$fixture/after.a" && \
       nm -gu "$fixture/after.a" | grep -Eq '(^|[[:space:]])_pginline_probe_replacement$' && \
       nm -gU "$fixture/after.a" | grep -Eq '(^|[[:space:]])_pginline_probe_caller$' && \
       ! nm -gu "$fixture/after.a" | grep -Eq '(^|[[:space:]])_pginline_probe_original$'; then
        printf 'LLVM_OBJCOPY=%s\n' "$candidate" >> "$GITHUB_ENV"
        echo "PASS: installed-darwin-macho-objcopy"
        exit 0
    fi
done
echo "::error::No usable installed Mach-O llvm-objcopy. Check the hosted image; source builds are intentionally disabled." >&2
exit 1
