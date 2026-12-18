# Realizing storage and external requests locally

[Realization.lean](../../lean/Cohesive/Realization.lean) checks a common question.
Which provider owns this exact entity or request, on which connection, and what
properties does it claim? The storage and HTTP profiles supply different
requirements. Lean generates the Rust codecs, rejection codes and required
feature sets. Rust checks them again before opening a connection. Host inputs
select loopback ports and supply the PostgreSQL URL. The model contains no secrets.

## Run the checks

From the repository root, use the pinned Lean toolchain, Z3, Cargo, Python 3.10+
and curl on PATH. The first check starts a local routing service and exercises
Freight. It runs in the Lean CI job.

```sh
(cd lean && lake build)
bash rust/package.sh
python3 -B rust/examples/realization.py
```

To add mixed storage, use Docker with both images available and a sibling
checkout containing the [public G0 revision](fulfillment/README.md#reproduce-the-development-check).

```sh
docker pull postgres:17-alpine
docker pull mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-EN20260810
python3 -B rust/examples/realization.py --evals ../cohesive-evals
python3 -B rust/examples/fulfillment/check.py --storage --evals ../cohesive-evals
```

The [runner](realization.py) provisions disposable loopback services, runs the
unchanged public workload and checks physical ownership, stale writes, a
lost acknowledgment, replay after reconnect and durability drift. The last
command verifies the original PostgreSQL-only baseline. These are correctness
checks. A curl process per exchange and a test gateway make timing comparisons
with native database clients misleading.

## Inspect the storage proof

The `postgres-serial/13` deployment profile separates the list of resources
from entity placements. The application still owns its semantic demands.
[Mixed.lean](../../lean/Examples/Mixed.lean) changes only the deployment.

```lean
open scoped Cohesive.ExpressionSyntax
open Cohesive.Infra Cohesive.Realization Benchmark

def mixed := realize service { localInfra with
  id := "fulfillment/mixed"
  resources := [.postgres database, stockAccount]
  placements := [
    store Order (.postgres database),
    store InventoryItem stockAccount
      (partitionBy := .field (path% partition))
      (independent := independentReads),
    store Reservation (.postgres database)] }
```

[Storage routing](../../lean/design/Storage.md) checks the typed contract and
point route before exporting the entity revision and connection. Inspect
`mixed.storagePlan` for all roots. Unplaced roots use the single PostgreSQL
coordinator. Equivalent explicit coordinator placements are implicit on the wire. Each Cosmos
resource owns exactly one pre-seeded root. The Rust library's
`connect_resources(("primary", url), &[("inventory", port)])` resolves gateways by
name. The generic CLI binds the coordinator URL, each [projection database](../PUBLICATION.md) URL and each declared gateway port
from the corresponding `COHESIVE_RESOURCE_<name>` variable. The adapter checks for missing and
duplicate names before it creates a pool.

Evaluate `mixed.assurance` in Lean or read `deployment.witnesses` in the
`inspect-infra` report. Each witness identifies an exact obligation, a named
resource and the rule used to discharge it. Rust independently derives and
compares the entire ordered list before opening connections.

| Entity | Required guarantee | Resource | Construction |
| --- | --- | --- | --- |
| Order | Durable receipts and create-if-absent | primary | PostgreSQL transaction |
| InventoryItem | Durable receipts | inventory | Conditional item replacement |
| Reservation | Durable receipts and create-if-absent | primary | PostgreSQL transaction |

For PostgreSQL, follow the requirement to `decisions[].rule` and its missing
observations. For a Cosmos witness, match the resource in `secondary[]` and
inspect `rule.features`, `rule.assumptions` and the observed row count.
A conditional update protects publication. It permits overlapping evaluations,
so requesting exclusive turns still blocks this profile. Queue loss acceptance
applies only to admission and cannot establish a missing storage premise.
The [serialized deployment](fulfillment/README.md#serialize-commands-on-selected-keys)
places inventory on PostgreSQL so that the same transaction can protect
observation, decision and publication. A coordinator lock alone cannot
protect a write to an independent Cosmos item.

[Assurance.lean](../../lean/Cohesive/Assurance.lean) defines what evidence each
construction requires. The [fulfillment theorem](../../lean/Examples/Proofs/Realization.lean)
checks the five witnesses for this declaration against explicit premises.
Build it with `cd lean && lake build Examples.Proofs.Realization`. It proves
conditional storage coverage. It cannot establish the truth of provider claims,
future readiness or correctness of the Rust adapters. Linking, scan consent,
transition verification and live qualification remain separate gates.

The design follows the C# [capability witnesses](../../src/Cohesive.Infra/Realization/InfrastructureCapabilityWitnesses.cs)
and [claim evidence](../../src/Cohesive.Assurance/ClaimEvidence.cs). This version
uses a closed catalogue of sufficient constructions. It has no search for
alternative protocols, signed evidence or long-term evidence reuse.

## Two storage authorities

[Mixed.lean](../../lean/Examples/Mixed.lean) reuses the verified
[application](../../lean/Examples/Benchmark.lean) and the local deployment defaults.
Supply `COHESIVE_RESOURCE_primary` and `COHESIVE_RESOURCE_inventory` for
`mixed.cohesive`. The PostgreSQL-only artifact rejects an extra inventory binding.

* PostgreSQL owns orders, reservations, workflow invocations and their local
  receipts. A logged route table pins each direct command occurrence to one root and key
  before dispatch. A failed dispatch can leave a route claim. Retry with the
  original identity and intent. Workflow identity is already pinned on admission.
* The [Cosmos adapter](../src/host/postgres/cosmos.rs) owns inventory.
  Each physical partition holds one conditional item with its pin, rows,
  version and receipts. Lookup and evaluation share one observation.
  Its ETag fences publication. A lost reply requires replay with the same
  occurrence and intent. Changing the SKU cannot evade the original receipt.
* The application author opts `details` into independent observations.
  This consent travels in the deployment and needs review when changing placement.
  Rust checks actual scan operators against the exact query revisions. The two
  workflow guards share the catalog but never scan inventory. The host joins a
  PostgreSQL statement snapshot and a separate inventory read in memory.
  The mixed example caps the remote input at 1,000 rows and 1 MiB including
  receipts, with 20,000 rows total. Exceeding a limit fails the operation.

The runner exercises the original scope placement and repeats G0 with
[identity](../../lean/Examples/BySku.lean) and
[composite](../../lean/Examples/ByScopeSku.lean) inventory routing.
The gateway uses one string partition path. It passes through the raw SKU
or the compact JSON array string for the ordered tuple. A dedicated container
per authority prevents aliasing between independently configured layouts.

For routes containing identity, setup writes one item per SKU, then creates
an immutable directory in the application scope. The host checks and caches
that ordered list on first access. A regular point lookup reads one item.
An unknown SKU returns absence. A missing or misrouted member fails the read.
For multiple items a scan reads them in directory order twice and requires
all ETags to agree across passes. This relies on current point observations,
ETags that change on each replacement and no deletion or reseeding. A changing
scan fails without returning a prefix. The directory has its own bounded read.
For N > 1 members the per-item limit is `floor(bytes / (2 × N))`,
reserving room for the second pass. Writes reserve
256 bytes for response overhead and fail when an item runs out of space.
Unused capacity in another partition cannot cover a hot SKU.

The two-account Rust test checks admission and binding order with a lazy pool.
The live emulator run exercises one Cosmos authority and PostgreSQL.

This follows the routing in [Aspire First](../../eng/examples/aspire-first/PostgresCosmosWorker/PostgresCosmosStorage.cs).
The [C# Cosmos adapter](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosEntityOutboxRepository.cs)
uses a transactional batch. The prototype requires pre-seeded remote rows
and serializes updates within each physical partition. Initialization across stores
can leave a remote item if the PostgreSQL commit fails. Recreate both disposable
stores in that case. There is no distributed transaction, cross-source snapshot,
or remote foreign key enforcement. The host-local Mixed deployment loses
pending admissions on restart. [DurableMixed](../../lean/Examples/DurableMixed.lean)
uses the same placement with the [receipt-backed journal](../RECOVERY.md#recovery-across-independent-authorities)
and a separate installation. [MixedSaga](../../lean/Examples/MixedSaga.lean)
uses the same inventory placement for [recoverable compensation](../RECOVERY.md#independent-saga-participants).

The Python gateway signs the [emulator REST requests](https://learn.microsoft.com/en-us/rest/api/cosmos-db/access-control-on-cosmosdb-resources)
with its public development key and forwards [conditional replacements](https://learn.microsoft.com/en-us/rest/api/cosmos-db/replace-a-document).
Rust owns decisions and replay. The host's `inspect-infra` report distinguishes
live observations from the assumption that the provider retains acknowledged
writes. The test does not establish durability across a provider outage.

## One external request

[FreightHttp.lean](../../lean/Examples/FreightHttp.lean) declares the routing
operation separately from [the load transition](../../lean/Examples/Shared/Freight.lean).
The provider advertises the input, output and declared failure schemas, a
versioned identity, a pinned route dataset and a side-effect-free calculation.
The [Rust binding](../src/plan/realization.rs) checks the contract fingerprint,
connection name, path and limits before dispatch. The host supplies
`COHESIVE_ROUTING_PORT`. The artifact is `freight-http.json`.

The request carries the provider revision, dataset and typed input. A response
must echo the provider and dataset and fit the 4 KiB budget within two seconds.

| Observation | Outcome |
| --- | --- |
| HTTP 200 with a valid result | Resume the Lean success handler to calculate the rate. |
| HTTP 422 with a declared error | Resume the failure handler with the provider's reason. |
| Timeout, outage, oversized reply, malformed payload or pin mismatch | Keep the ticket pending. Neither handler runs. |

The host may explicitly redispatch the same pending ticket under the repeatability
assumptions. It never retries automatically. Tickets live in memory and cannot
survive a process restart. The provider echo checks correlation with the declared
operation and dataset, without authenticating the peer. This local profile is
unsuitable for payments or any operation with an external business side effect.
See the [C# integration qualification model](../../src/Cohesive.Integrations/IntegrationQualification.cs)
for the broader set of interaction and recovery policies.
