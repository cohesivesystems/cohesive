#!/usr/bin/env bash
# Exercise the MCP example with independent SQL writes in a disposable database.
set -euo pipefail
cd "$(dirname "$0")"
dotnet build ExternalPostgres.csproj -v:q
container=$(docker run --rm -d -p 127.0.0.1::5432 -e POSTGRES_PASSWORD=example postgres:16-alpine)
trap 'docker stop "$container" >/dev/null' EXIT
for _ in {1..80}; do
    if docker exec "$container" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep .25
done
endpoint=$(docker port "$container" 5432/tcp)
export METER_DATABASE="Host=127.0.0.1;Port=${endpoint##*:};Database=postgres;Username=postgres;Password=example"
writer=(docker exec -i "$container" psql -X -v ON_ERROR_STOP=1 -U postgres)
"${writer[@]}" < writer.sql
check() {
    local actual
    actual=$(dotnet run --no-build --project ExternalPostgres.csproj -- "$1")
    if [[ $actual != "$2" ]]; then
        echo "Site $1 expected $2, received $actual" >&2
        exit 1
    fi
}
# Meter 1 meets both thresholds. Meter 2 exceeds one only after summing its
# readings. Meter 3 has a missing rule, even for zero units. Meter 5 is silent.
check 7 '[{"MeterId":1}]'
check 8 '[{"MeterId":4}]'
check 9 '[]'
"${writer[@]}" -c "INSERT INTO channel_rule VALUES ('spare', 0)"
check 7 '[{"MeterId":1},{"MeterId":3}]'
"${writer[@]}" -c "UPDATE channel_rule SET maximum=6 WHERE channel='power'"
check 7 '[{"MeterId":1},{"MeterId":2},{"MeterId":3}]'
"${writer[@]}" -c "DELETE FROM channel_rule WHERE channel='heat'"
check 7 '[{"MeterId":3}]'
check 8 '[]'
echo 'External PostgreSQL relation checks passed.'
