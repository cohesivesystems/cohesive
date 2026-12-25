#!/usr/bin/env bash
# Build a host-platform developer bundle and a minimal standalone deployment.
set -euo pipefail
cd "$(dirname "$0")/.."
cargo build --manifest-path rust/Cargo.toml --release --locked --features databases
cargo build --manifest-path rust/Cargo.toml --release --locked --features databases --example freight_http
out="$PWD/rust/target"
export PATH="$out/release:$PATH"
(
  cd lean
  lake build Examples.FreightHttp Examples.Shared.DurablePacking
  for entry in Examples/*.lean; do
    name="$(basename "$entry" .lean | tr '[:upper:]' '[:lower:]')"
    case "$name" in
      tendercarrier|tenderrounds)
        prefix=tender
        if [[ "$name" == tenderrounds ]]; then prefix=rounds; fi
        cohesive protocol "$entry" "$out/$name-protocol.cohesive" protocol
        cohesive deployment "$entry" "$out/$name.cohesive"
        for role in broker carrier manager; do
          cohesive participant "$entry" "$out/$prefix-$role.cohesive" "$role"
        done ;;
      tenderservice) cohesive protocol "$entry" "$out/$name.cohesive" ;;
      demandclassifier|runningdemand|windoweddemand) cohesive computation "$entry" "$out/$name.cohesive" ;;
      keyed) cohesive keyed "$entry" "$out/$name.cohesive" ;;
      freighthttp) lake env lean --run "$entry" > "$out/freight-http.json" ;;
      durablepacking) cohesive build "$entry" "$out/$name.cohesive" ;;
      durable*|stockreview|atomic|batched|byscopesku|bysku|import|invoke|mixed|mixedsaga|receivers|remainder|saga|scoped|serialized)
        cohesive deployment "$entry" "$out/$name.cohesive" ;;
      migration|ordersplit)
        cohesive migration "$entry" "$out/$name.cohesive"
        if [[ "$name" == ordersplit ]]; then
          cohesive subscription "$entry" "$out/$name-subscription.cohesive"
        fi ;;
      freight) continue ;; # Single-request profile consumed by the freight example.
      availability|configurationsync|cutover|demand|flows|history|interactions|loadsearch|loadsearchcdc|multiplex|picking|protocols|reassignment|tender) continue ;; # Libraries or graph inspection only.
      benchmark) continue ;; # Shared application. Two entry points below.
      benchmarkdeployment) cohesive deployment "$entry" "$out/benchmark.cohesive" ;;
      orderqueries|cancellablepacking|benchmarkapplication) cohesive build "$entry" "$out/$name.cohesive" ;;
      queries|reservationavailability|activedemand|demandpage|reservationpage|stockpage) cohesive query "$entry" "$out/$name.cohesive" ;;
      *) cohesive build --browser "$entry" "$out/$name.cohesive" ;;
    esac
  done
)
tar -czf "$out/cohesive-service.tar.gz" -C "$out" fleet.cohesive -C "$out/release" cohesive-runtime
tar -czf "$out/cohesive-fulfillment.tar.gz" -C "$out" benchmark.cohesive -C "$out/release" cohesive-runtime
mkdir -p "$out/sdk/bin"
cp "$out/release/cohesive" "$out/release/cohesive-runtime" "$out/sdk/bin/"
tar -czf "$out/cohesive-sdk.tar.gz" \
  -C "$out/sdk" bin/cohesive bin/cohesive-runtime \
  -C "$PWD/lean" lean-toolchain lakefile.toml lake-manifest.json Cohesive Cohesive.lean Bridge/Main.lean Examples Examples.lean Tests/Entities.lean Tests/Enums.lean Tests/References.lean Tests/SMT.lean Tests/Runtime.py Tests/RuntimeCodecs.lean Tests/ImportCodecs.lean Tests/Frame.py Tests/FrameCodecs.lean Tests/JournalCodecs.lean Tests/Definitions.py Tests/DefinitionPins.lean Tests/Rooted.lean Tests/Queries.lean Tests/Queries.py Tests/Placement.py Tests/PlacementCodecs.lean Tests/Aggregates.py Tests/Live.py Tests/ApplicationQueries.py Tests/DurablePacking.py Tests/ChildWait.lean Tests/OrderQueries.lean
echo "Created $out/cohesive-{sdk,service,fulfillment}.tar.gz"
