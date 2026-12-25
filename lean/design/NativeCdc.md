# Native change capture for durable subscriptions

[Load Search](../Examples/LoadSearch.lean) maintains one document per load.
A stop can move between loads. A Facility can arrive later, change its
name or disappear. The same relation determines how to rebuild each
affected document from the committed working set.

```lean
def changes := subscription "load_search" {
  source := "dispatch"
  maintain := .view search ⟨"load/search", 2⟩ "Examples/LoadSearch.lean"
  settlement := .selected ["loads", "stops"]
}

def feeds : List ChangeFeedBinding := [
  changeFeed (Postgres.logicalReplication loadsTable {
    publication := "loads_pub", slot := "loads_search"
  }) (id := "load-events"),
  changeFeed (Postgres.logicalReplication stopsTable {
    publication := "stops_pub", slot := "stops_search"
  }),
  changeFeed (Mongo.changeStream directory)
]

def capture : Portable.Wire.Runtime.SubscriptionPlacement ChangeFeedProvider := {
  source := .feeds feeds
  publication := .postgres "warehouse"
}

def deployment := changes.realize capture
```

`changes.graph` contains three feed inputs and two receipt flows.
The Facility input advances by saving its resume token. Each PostgreSQL
input requires feedback after publication. For a uniform contract use
`.explicit` for all PostgreSQL or `.cursor` for all MongoDB. Lean and Rust
check input coverage, aliases, settlement and duplicate bindings before
contacting a database. The same binding works for a migration with
multiple destinations. Shared inputs need one feed each.

## Feed identity and provider selection

Each binding selects a [versioned adapter](AdapterExtensions.md). The host
checks the complete profile against a locally registered factory. Inspect
it with `jq '.model.placement.source.feeds[].provider.adapter' "$artifact"`.


The [change feed binding](https://github.com/cohesivesystems/cohesive/issues/1234)
separates three identities in this example.

| Identity | Example | Used for |
| --- | --- | --- |
| Logical input | `loads` | Change images, impact routing, page count and settlement requirement |
| Feed ID | `load-events` | Scoped provider cursor within this deployment |
| Physical source | `ops`, `loads`, `loads_pub`, `loads_search` | Connection lookup, table mapping, publication and slot verification |

`changeFeed` takes the input from the existing mapping. By default it
also uses the input name as the feed ID, as for `stops` and `facilities`.
Override the ID when a position needs its own name. One logical input
requires exactly one binding even when several destinations consume it.
A second provider for that input or a duplicate ID fails admission.

Lean sorts the bindings by ID and selected receipt inputs by name before
serialization. Rust rejects noncanonical artifacts. Reordering declarations
therefore preserves the artifact fingerprint and round-robin polling order.
Renaming an ID or changing a provider changes the deployment and prevents
reuse of existing progress. Provider cursors and logical page counters
are updated in the same warehouse transaction.

## Match subscription requirements to delivery evidence

[Issue #1239](https://github.com/cohesivesystems/cohesive/issues/1239)
separates the application's demand from the evidence supplied by a reader.
For example, to require transaction-aligned pages on every input, try
this in a module importing `Examples.LoadSearch`.

```lean
open Cohesive LoadSearch

def aligned := { LoadSearch.changes with
  requirements := { guarantees := [.transactionAligned], minPageCapacity := 2 } }

#eval aligned.requirements.effective.guarantees.map Lean.toJson
#eval (aligned.requirements.gaps Mongo.stream.profile.capabilities.delivery).map toString
```

The second expression reports both gaps on Facilities. The collection
reader cannot preserve multi-document transactions and delivers at most
one change per page. Selecting a PostgreSQL reader for Stops cannot supply
either missing fact for Facilities.

| Evidence on one input | PostgreSQL pgoutput | MongoDB change stream | Retained PostgreSQL catalog |
| --- | --- | --- | --- |
| Complete mutations, deletes and applicable before/after images | Yes | Yes within the single-document profile | Required of producer |
| Stable order and resumption at saved position | Per table | Per collection | One global log |
| `transactionAligned` | One transaction on this table | Unavailable | Unavailable |
| `retainedStart` | Unavailable | Unavailable | Baseline and full log |
| Page capacity in changes | 100 | 1 | 100 |
| Guaranteed history duration | Unspecified | Unspecified | Unspecified |
| Settlement | Explicit | Cursor | Either uniform policy |

The [rooted interpreter](../Cohesive/Relations/Feed.lean) imposes the first
two rows even with empty application requirements. Moving a stop needs
both owners. Skipping a mutation can invalidate the next before image.
A provider that supplies only latest upserts therefore fails admission.
`everyMutation` concerns capture. A page publishes a single result and does
not expose every intermediate state as an audit trail.

`minPageCapacity` is a required supported size within the documented byte
and source limits. Small pages are valid. An oversized response fails
before cursor advancement, including for third-party readers. A positive
`minRetentionMs` requires a declared replay window in milliseconds for
the cursor and all required images. Zero accepts an unspecified duration.
The flow still requires recovery until settlement. A checkpoint alone
cannot guarantee that the source will keep history for a specified time.
No built-in advertises a duration. A bound supplied by an extension is
conditional on its operating assumptions. This check gives no freshness SLA.

Lean checks a single profile per input. Rust reconstructs the minimum
from generated Lean data, verifies the pinned profile against trusted
registrations, and checks it before opening resources. Missing guarantees
and unknown or insufficient bounds are separate diagnostics. Changing
explicit demand changes the publication pin. Default demand is omitted,
preserving existing retained catalog deployments. Independent readers
now implement `cohesive/change-feed@2`. Rebuild older feed artifacts and
provision a new consumer under the writer fence described below.

## Inspect the channels behind the subscription

[Subscription.channels](../Cohesive/Relations/Synchronization.lean) runs the
same assessment as `realize` and returns all decisions, including rejected
alternatives. From `lean/`, compare these two examples.

```sh
lake env lean --run Examples/LoadSearchCdc.lean channels
lake env lean --run Examples/OrderSplit.lean channels
```

| Logical input | Change directions | Feedback after commit | Ordering domain |
| --- | --- | --- | --- |
| Load Search, loads | One impact calculation | One PostgreSQL receipt | `loads`, even with feed ID `load-events` |
| Load Search, facilities | One impact calculation | None, cursor saved with publication | `facilities` |
| OrderSplit, orders | Two destinations | One shared receipt | `orders` within the retained catalog |

Each assessment identifies the reader, publication resource and linked
flow IDs. A channel rejection names the flow and its source location.
`gaps` explains unmet reader requirements, including the reader facts
needed for transport. `FeedAssessment.accepted` checks both. For example,
a MongoDB reader can support the channel and still fail a demand for
transaction-aligned pages.

The [channel compiler](Interactions.md#linking-and-matching) checks all
directions for one input together. A stable order and scoped replay
positions distinguish equal-valued changes. Resumption plus durable
publication support retry. A requested replay window adds a history
obligation while keeping unsettled work recoverable. An explicit receipt
needs retry until settlement, with no history requirement of its own.
These claims assume a fenced baseline, surviving source history, durable
warehouse commits and idempotent feedback. History loss stops processing.

Like the [C# materialization channel model](../../src/Cohesive.Storage/Materialization/MaterializationChannelSemantics.cs),
the compiler derives coupling from the maintenance plan. All destinations,
the checkpoint and any pending receipt commit together. Provider confirmation
can happen later. Per-input reports for a retained catalog describe the
same physical cursor. Separately bound inputs have their own positions
and no cross-source ordering guarantee.

For [#1244](https://github.com/cohesivesystems/cohesive/issues/1244), Lean
specializes the shared matcher for the supported pull protocol. A compile-time
check enumerates the order and replay evidence, both settlement modes and
representative history bounds. Rust checks the generated minimum and
application demand against the exact registered reader. The report stays
derived, so this change adds no second deployment authority or checkpoint
migration. A new publication protocol or a different admission rule will
need its own conformance checks.

## Provision a bounded Load Search deployment

Use PostgreSQL 17 with logical WAL enabled, two available replication
slots and a role permitted to read the tables, inspect server identity
(`pg_control_system()`), decode and advance the slots. Supply the
connection URL as `COHESIVE_RESOURCE_ops`. Use a MongoDB 8 replica set
with permission to list collections, find and watch. Include the database
in `COHESIVE_RESOURCE_directory`. Set `COHESIVE_RESOURCE_warehouse` to
a PostgreSQL database where the worker may create and maintain its
publication table. The warehouse may be on a separate server.

1. Seed the source tables and collection. The [live fixture](../../rust/examples/native_cdc.py)
   shows the exact schema. Stop writers, drain in-flight writes and wait
   for all seed data to be durable and majority-visible. **Keep writers
   paused until provision succeeds**. The runtime cannot enforce this
   fence across databases.
2. Configure dedicated resources on the operations server. Each slot
   belongs to one consumer and input. Use fresh names for a new consumer.
   Never advance, consume, reassign or recreate a live slot externally.

```sql
ALTER TABLE public.loads REPLICA IDENTITY FULL;
ALTER TABLE public.stops REPLICA IDENTITY FULL;
CREATE PUBLICATION loads_pub FOR TABLE public.loads;
CREATE PUBLICATION stops_pub FOR TABLE public.stops;
SELECT pg_create_logical_replication_slot('loads_search', 'pgoutput');
SELECT pg_create_logical_replication_slot('stops_search', 'pgoutput');
```

3. Enable pre- and post-images on the existing Facility collection.

```js
db.runCommand({collMod: "facilities", changeStreamPreAndPostImages: {enabled: true}})
```

4. Run from `lean/`. PostgreSQL alone needs the `databases` feature.
   The mixed example uses the optional `mongodb` build.

```sh
lake build
cargo build --manifest-path ../rust/Cargo.toml --locked --features mongodb --bins
bin=../rust/target/debug
artifact=$(mktemp -d)/search.cohesive
"$bin/cohesive" subscription Examples/LoadSearchCdc.lean "$artifact"
search_subscription() {
  "$bin/cohesive-runtime" subscription "$artifact" "$@"
}
search_subscription provision
search_subscription status
```

5. Resume writers. Schedule `search_subscription poll` repeatedly. Inspect
   `through`, `pending`, `result.checkpoints` and `result.extents` with
   `status`. Repeating provision on the same deployment preserves progress.
   Only the [retained log](Subscriptions.md) accepts `retain` and `append`.

## What commits and how recovery works

One poll starts after the last input that delivered changes and visits
each feed at most once until it finds work. It commits at most one
single-table transaction or one document event. A single upstream commit
spanning tables can appear in separate polls. Independent inputs have no
shared source transaction or global commit order. Use this deployment
only when intermediate states are acceptable.

The warehouse transaction locks the subscription, checks before images
and atomically replaces the working set, all result extents, logical
progress, scoped provider positions and any receipt obligation. An idle
poll may update provider positions without advancing logical counts.
Native positions are private to the checkpoint. After a failed call,
retry the same deployment. Outstanding feedback takes the entire next
turn. A failed local confirmation after successful feedback is safe to
retry. A new worker needs no previous session.

- **PostgreSQL.** The [adapter](../../rust/src/host/subscription/native/pg.rs)
  uses SQLx and the [logical decoding SQL functions](https://www.postgresql.org/docs/17/functions-admin.html#FUNCTIONS-REPLICATION).
  It peeks [pgoutput v1](https://www.postgresql.org/docs/17/protocol-logicalrep-message-formats.html)
  and advances the slot only to a durably saved position. An empty decode
  can checkpoint a flush LSN sampled before the peek after 16 MiB of
  unrelated WAL. A later turn confirms that fence. A server restart can
  rewind slot feedback. The worker reconfirms the saved LSN and rejects
  a slot already ahead. The contract pins the server, database, publication,
  table, storage identity and column layout. Require permanent exclusive
  slots, stable schema and a single unfiltered ordinary table in `public`
  per publication. Include all columns and mutation kinds. Supported
  columns are non-null text, varchar, integer, bigint and boolean. Missing
  images, truncation and unsupported protocol records block progress.
- **MongoDB.** The [adapter](../../rust/src/host/subscription/native/mongo.rs)
  opens a [collection change stream](https://www.mongodb.com/docs/manual/changeStreams/)
  before the baseline scan. A long-lived reader reuses its driver pool for the
  same resource and Tokio runtime. A new process, runtime or resource requires
  a new pool. Every poll reopens the stream at durable progress, checks the
  collection UUID, maps the
  logical key to `_id` and requires exact images. A current-state lookup
  could observe a later update or delete. The worker resumes after the
  event token or an idle post-batch token. Multi-document transactions,
  missing images, expired history and collection replacement block progress.

## Operational limits and C# comparison

The C# PostgreSQL logical replication source, baseline handoff and
MongoChangeFeed inform the settlement and recovery rules in
[issue #1231](https://github.com/cohesivesystems/cohesive/issues/1231).
The C# [rooted synchronization builder](../../src/Cohesive.Storage/Materialization/Authoring/RootedSynchronization.cs)
also checks unique feed IDs, exact coverage and selected delivery evidence.
Its [runtime binding](../../src/Cohesive.Storage/Materialization/MaterializationRebuildExecution.cs)
checks source and channel identity. Lean and Rust pin the provider through
the deployment and check the live source scope on use.

As in the C# [capability matcher](../../src/Cohesive.Storage/Materialization/MaterializationCapabilities.cs)
and [channel compiler](../../src/Cohesive/Execution/ChannelRealization.cs),
a deployment needs one coherent witness. The C# PostgreSQL adapter
distinguishes transaction alignment from before images. The Cosmos
managed reader illustrates latest-version delivery. This implementation
checks fixed profiles for a single maintenance algorithm. Selecting an
alternative algorithm, composing auxiliary channels, negotiating byte
budgets and running managed push feeds remain separate work.

This first profile uses an operator fence in place of an exported snapshot
handoff. It relies on trusted, durable warehouse state and stable resource
bindings. Its digests detect inconsistent state but do not authenticate
external checkpoints. It cannot detect every drop and recreation under the
same name. Avoid concurrent DDL and independent changes to the slots,
publication table and source mappings. Automated preparation, failover,
online bootstrap and lag management remain open.

The [subscription limits](Subscriptions.md#scope-and-evidence) apply,
including 1,000 rows per input and 100 changes per page. Each PostgreSQL
message is limited to 64 KiB. Oversized transactions block the input
without acknowledging a prefix. PostgreSQL may decode a whole transaction
on the server before the client limit applies. Bound producer transactions
and monitor retained WAL, oplog and image history. Schedule polls frequently
enough to keep up. A blocked input can stall the subscription. Recover lost
history with a fresh fenced baseline and consumer, then reconcile before
switching readers. Retire unused slots explicitly.

Run `python3 -B ../rust/examples/native_cdc.py` from `lean/` after the build
with Docker images `postgres:17-alpine` and `mongo:8.0` present. The test
compares fresh processes to clean Lean rebuilds across two PostgreSQL
servers and a replica set. It interrupts publication and confirmation,
checks slot feedback and idle progress, queues a document update followed
by a delete, and exercises source replacement and oversized transactions.
