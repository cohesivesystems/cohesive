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

def deployment := changes.realize {
  source := .feeds feeds
  publication := .postgres "warehouse"
}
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

This replaces both the experimental `.native` deployment from #1232 and
the provider tags from #1235. Rebuild those independent-feed artifacts
and provision a fresh consumer and dedicated slots under the writer fence
below. There is no automatic checkpoint conversion. Retained catalog
deployments keep their existing wire format.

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

- **PostgreSQL.** The [adapter](../../rust/src/host/postgres/rooted/subscription/native/pg.rs)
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
- **MongoDB.** The [adapter](../../rust/src/host/postgres/rooted/subscription/native/mongo.rs)
  opens a [collection change stream](https://www.mongodb.com/docs/manual/changeStreams/)
  before the baseline scan. It checks the collection UUID, maps the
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
the deployment and check the live source scope on use. The two supported
providers have fixed image and delivery limits. Negotiated limits,
independent channel plans, managed push feeds and additional providers
such as Cosmos DB remain outside this profile.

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
