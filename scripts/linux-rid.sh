#!/usr/bin/env bash
# Source this file in Linux build/test scripts. Detect the real runner, not
# a caller-supplied RID. Native isolation requires glibc and kernel >= 5.9.
[[ "$(uname -s)" == Linux ]] || { echo "PgInline native builds require Linux." >&2; exit 1; }
case "$(uname -m)" in
    x86_64) PGINLINE_RID=linux-x64 ;;
    aarch64) PGINLINE_RID=linux-arm64 ;;
    *) echo "Unsupported Linux architecture: $(uname -m)" >&2; exit 1 ;;
esac
PGINLINE_GLIBC="$(getconf GNU_LIBC_VERSION 2>/dev/null || true)"
[[ "$PGINLINE_GLIBC" =~ ^glibc[[:space:]]+([0-9]+\.[0-9]+([.][0-9]+)?)$ ]] || {
    echo "PgInline requires GNU libc (musl is unsupported)." >&2; exit 1;
}
glibc_version="${BASH_REMATCH[1]}"
[[ "$(printf '%s\n' 2.39 "$glibc_version" | sort -V | head -n 1)" == 2.39 ]] || {
    echo "PgInline requires glibc 2.39 or later." >&2; exit 1;
}
# The CI matrix passes its expected runner RID and this check is fail closed.
[[ -z "${PGINLINE_EXPECT_RID:-}" || "$PGINLINE_EXPECT_RID" == "$PGINLINE_RID" ]] || {
    echo "Expected $PGINLINE_EXPECT_RID but running $PGINLINE_RID." >&2; exit 1;
}
export PGINLINE_RID PGINLINE_GLIBC
