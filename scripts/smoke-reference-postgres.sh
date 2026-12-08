#!/usr/bin/env bash
# Differential test only. The reference server is stock PostgreSQL, isolated
# in a disposable container with no network. The traced PgInline host never
# connects to it or launches it.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
[[ $# == 2 ]] || { echo "Usage: $0 native-aot-test-executable evidence-directory" >&2; exit 2; }
app="$(realpath "$1")"
evidence="$(realpath "$2")"
sql="$root/tests/parity/pg17.sql"
image="postgres:17.5-bookworm"
docker pull "$image"
docker image inspect "$image" --format '{{json .RepoDigests}}' | tee "$evidence/reference-image.log"
image_id="$(docker image inspect "$image" --format '{{.Id}}')"
container="$(docker run --rm -d --network none -e POSTGRES_HOST_AUTH_METHOD=trust \
    -e POSTGRES_INITDB_ARGS='--locale=C --encoding=UTF8' "$image_id")"
trap 'docker rm -f "$container" >/dev/null 2>&1 || true' EXIT
ready=false
for attempt in $(seq 1 60); do
    # Require the final server, not the temporary initdb server.
    if docker exec "$container" pg_isready -q -U postgres -h 127.0.0.1; then
        ready=true
        break
    fi
    sleep 1
done
[[ "$ready" == true ]]
[[ "$(docker exec "$container" psql -X -Atq -U postgres -d postgres -c "SHOW server_version_num")" == 170005 ]]
docker exec -i "$container" psql -X -Atq -v ON_ERROR_STOP=1 -U postgres -d postgres \
    < "$sql" > "$evidence/reference.jsonl"
mkdir "$evidence/parity-host"
(
    cd "$evidence/parity-host"
    strace -f -qq -s 4096 -e trace=process -o "$evidence/parity.trace" \
        "$app" --reference-parity "$evidence/parity-data" "$sql"
) | tee "$evidence/parity.log"
python3 "$root/scripts/verify-host-trace.py" "$evidence/parity.trace" "$app"
python3 - "$evidence/reference.jsonl" "$evidence/parity.log" <<'PY'
from decimal import Decimal
import json
from pathlib import Path
import sys
def load(lines):
    cases = {}
    for line in lines:
        value = json.loads(line, parse_float=Decimal)
        if not isinstance(value, list) or not value or not isinstance(value[0], str) or value[0] in cases:
            raise SystemExit(f"Invalid or duplicate reference case: {line}")
        cases[value[0]] = value[1:]
    return cases
reference = load(Path(sys.argv[1]).read_text().splitlines())
actual = load(line.removeprefix("PARITY ") for line in Path(sys.argv[2]).read_text().splitlines() if line.startswith("PARITY "))
expected = {"engine", "scalar-null-json", "aggregate", "unicode-uuid-bytea",
            "temporal", "array-range", "json-recordset", "cte-window", "join",
            "upsert", "update-returning", "savepoint", "sql-prepare", "sqlstates",
            "pg18-gates", "procedure", "final"}
if reference.keys() != expected or actual.keys() != expected:
    raise SystemExit(f"Incomplete reference fixture: reference={sorted(reference.keys() ^ expected)}, actual={sorted(actual.keys() ^ expected)}")
for key in reference:
    if reference[key] != actual[key]:
        raise SystemExit(f"PostgreSQL 17.5 parity mismatch {key}: {reference[key]!r} != {actual[key]!r}")
print(f"Verified {len(reference)} deterministic SQL cases against stock PostgreSQL 17.5.")
print("PASS: stock-postgresql17-parity")
PY
