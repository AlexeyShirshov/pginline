#!/usr/bin/env bash
# Compatibility entry point; now supports both validated Linux architectures.
set -euo pipefail
exec bash "$(dirname "$0")/build-pgvector-linux.sh" "$@"
