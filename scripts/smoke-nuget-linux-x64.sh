#!/usr/bin/env bash
# Compatibility entry point; uses the combined Linux package.
set -euo pipefail
exec bash "$(dirname "$0")/smoke-nuget-linux.sh" "$@"
