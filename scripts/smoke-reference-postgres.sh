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
# Stock reference captured by the successful #74 Linux x64 AOT job.
image="postgres:17.5-bookworm@sha256:fbcea1bd13b6a882cd6caa6b58db3ae5c102efe50ec625b3e2a5cbc50db5bfe4"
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
# Independently reproduce the committed stock snapshot on every x64 AOT
# candidate run. Other RIDs use the same snapshot without a server.
python3 "$root/scripts/verify-reference-postgres.py" "$evidence/reference.jsonl" --stock
python3 "$root/scripts/smoke-installed-parity.py" "$evidence" linux-x64 native-aot -- "$app"
echo "PASS: stock-postgresql17-parity"
