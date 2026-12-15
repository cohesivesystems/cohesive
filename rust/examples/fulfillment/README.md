# Standalone order fulfillment for G0

The [Lean application](../../../lean/Examples/Benchmark.lean) runs on PostgreSQL
through a native Rust host. This is a development baseline for
[#725](https://github.com/cohesivesystems/cohesive/issues/725).
The service runs without Aspire, .NET, Lean or an evaluator at runtime.

## Reproduce the development check

From the repository root, use the checked-in Lean toolchain, Z3 on PATH,
Rust with Cargo, Python 3.10+ and Docker. The runner creates a fresh container
for each suite and publishes PostgreSQL only on loopback.

```sh
(cd lean && lake build Examples.Proofs.Benchmark)
bash rust/package.sh
docker pull postgres:17-alpine
python3 -B rust/examples/fulfillment/check.py --evals ../cohesive-evals
```

Omit `--evals` for the independent CI smoke test. It includes an intentional
receipt constraint failure (SQLSTATE 23514). The failed insert must leave
no reservation. The earlier stock decrement and order submission must survive.
It also checks compensation, replay, setup gating and the stored model pin.
Run `cargo test --manifest-path rust/Cargo.toml --features databases --locked --example fulfillment`
for capacity and encoding tests.

With a local evaluator checkout, [check.py](check.py) reads only the shared
[public suite](https://github.com/cohesivesystems/cohesive-evals/blob/2859341b0836965113c317177d35351e05facae5/cross-layer/order-fulfillment/conditions/conventional/tests/contract_tests.py)
and its HTTP client and error module from commit
`2859341b0836965113c317177d35351e05facae5`. It runs the suite unchanged against
its own seed on a second database. The baseline produces 52 observations.
The evaluator working tree is unused. No grader or task is packaged.

## Run the service

Extract `rust/target/cohesive-fulfillment.tar.gz` on the build platform.
Set `COHESIVE_POSTGRES_URL` to a dedicated empty UTF-8 PostgreSQL 17 database.
The setup user needs permission to create the `cohesive` schema. The serving
role needs schema usage, table reads, entity inserts and updates, receipt
inserts and access to the identity sequence. The SQLx profile requires verified
TLS except for explicit `sslmode=disable` with a loopback IP.

```sh
echo '{"orders":[],"inventory":[{"sku":"widget","available":5}],"reservations":[]}' > seed.json
FULFILLMENT_SETUP=1 ./fulfillment benchmark.cohesive --seed seed.json
COHESIVE_ADDR=127.0.0.1:8080 ./fulfillment benchmark.cohesive
```

Setup validates rows and reservation references before publication. Repeating
setup fails. The listener checks the artifact digest and insert-only bindings
against the deployment record. Use a fresh database when changing the model.
There is no HTTP setup path. This local host supplies one fixed partition and
has no authentication layer.

```sh
base=http://127.0.0.1:8080
curl -sS -X POST "$base/orders"
# Copy the returned id into ORDER_ID.
curl -sS -H 'Content-Type: application/json' -d \
  "{\"requestId\":\"demo\",\"orderId\":\"$ORDER_ID\",\"sku\":\"widget\",\"quantity\":2}" \
  "$base/fulfillment"
# Poll the returned resultUrl on the same host until completion.
curl -sS "$base/orders/$ORDER_ID/details"
```

## What runs where

* Lean owns the order, stock and reservation schemas, guards, outcomes,
  existing-reservation checks, compensation and correlated details query.
  The [ordinary Lean proofs](../../../lean/Examples/Proofs/Benchmark.lean)
  establish invariant preservation for both adjustments and exact restoration
  on immediate compensation with the same quantity and no intervening write.
  They concern the decisions, independent of delivery and database behavior.
* The [PostgreSQL adapter](../../src/host/postgres.rs) interprets the same
  prepared commands and serial workflow as the local host. Each existing
  command row is locked during its decision. Its mutation and receipt commit
  together. The reservation command gets a private initializer on a vacant key
  and can only insert. The deployment pins this choice. A workflow step is
  identified by admission ID and compiled task slot, so this profile rejects
  loops, forks, waits and child calls. A receipt collision fails the transaction.
* Key lookups run in PostgreSQL. Catalog queries read one ordered statement
  snapshot per invocation and execute filters, joins and collection in Rust.
  This JSONB adapter has no SQL pushdown. It rejects snapshots over 20,000
  source rows and retains the interpreter work limit. These limits can fail
  small results over large datasets. They are separate from the public limits
  of 1,000 reservations and 1,000,000 encoded bytes per view.
* [main.rs](main.rs) maps the eight [public routes](https://github.com/cohesivesystems/cohesive-evals/blob/2859341b0836965113c317177d35351e05facae5/cross-layer/order-fulfillment/conditions/cohesive/CONTRACT.md)
  to named application methods. JSON Lines names serve as local handles.
  There is no public JSON Lines listener. [views.rs](views.rs) sorts by UTF-16
  ordinal ID and encodes each response for its own size check.
* [queue.rs](queue.rs) retains the first 1,000 admitted request identities and
  results for this host lifetime. A single worker survives caller disconnects.
  Duplicate input returns the same operation even after failure or at capacity.
  A conflicting reuse returns 409. Physical failures surface as execution
  failures and can leave earlier steps committed. No automatic retry, crash
  recovery or isolation across independent intents is promised.

## Qualification still open

The public run exercises HTTP behavior. It does not register a scored condition.
The HTTP mapping, setup format and worker are example-specific Rust code.
Follow-up work includes generated bindings, a pinned SDK and image digest,
an isolated editable application outside the SDK source tree and qualification
with the evaluation maintainers. Keep benchmark materials outside that workspace.
