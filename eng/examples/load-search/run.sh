#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
export COMPOSE_PROJECT_NAME="load-search-$$"
trap 'docker compose down -v' EXIT
docker compose up -d
for attempt in {1..60}; do
    if docker compose exec -T sql pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
dotnet run -- "$(docker compose port sql 5432)" "$(docker compose port documents 27017)"
