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
for attempt in {1..60}; do
    if docker compose exec -T documents mongosh --quiet --eval 'db.adminCommand({ping:1})' >/dev/null 2>&1; then break; fi
    sleep 1
done
docker compose exec -T documents mongosh --quiet --eval '
    rs.initiate({_id:"loadSearch", members:[{_id:0, host:"localhost:27017"}]})
    for (let i=0; i<60 && !db.hello().isWritablePrimary; i++) sleep(1000)
    if (!db.hello().isWritablePrimary) throw new Error("No writable MongoDB primary")
'
sql=$(docker compose port sql 5432)
if [[ "${1:-}" == "--adapter-tests" ]]; then
    COHESIVE_POSTGRES_LOGICAL_REPLICATION_TEST_CONNECTION_STRING="Host=${sql%:*};Port=${sql##*:};Database=postgres;Username=postgres;Password=local-example" \
        dotnet test ../../../src/Cohesive.Tests/Cohesive.Tests.csproj -c Release \
        --filter 'FullyQualifiedName~PostgresLogicalReplicationIntegrationTests.CreateTable|FullyQualifiedName~PostgresLogicalReplicationIntegrationTests.LocalPostgres_CreateTableAsync|FullyQualifiedName~PostgresLogicalReplicationContractsTests|FullyQualifiedName~PostgresRelationQuerySourceReaderTests.LogicalReplication'
fi
dotnet run -- "$sql" "$(docker compose port documents 27017)"
