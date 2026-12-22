# External page publication and online corrections

[PageSource.lean](../Cohesive/Relations/PageSource.lean) reports source requirements for a deployment. Call `deployment.pageSourceNeeds true` during a mixed-writer rollout. A scaled read by itself does not say that old scanners still run. Compare evidence from **one configured authority** with `deployment.missingPageSourceGuarantees evidence true`. Use `deployment.bindPageSource evidence true` for admission. The Lean generator emits the same requirement matrix into Rust. Each adapter supplies observations from trusted host code, never from the model. Capability admission checks coverage. It cannot prove the correctness of an implementation.

The normal PostgreSQL connection checks the reader profile. Use
`connect_online_databases(primary, gateways, databases, migration)` when a
mixed-writer upgrade also publishes to named PostgreSQL projections.
Projection databases are asynchronous destinations. Only the coordinator
can own captured entities, and the Elasticsearch gateway must have a distinct
name. Missing evidence fails before any connection is created.

`connect_online` adds mandatory migration evidence from the host before a connection can serve legacy and precise writers together. The migration operator must explicitly choose this mode. Live qualification still checks source columns and capture. The host owns verification of writer hooks and backfill. A scaled reader alone cannot make those guarantees.

Snapshot admission counts the arrays across all sources before converting
row objects. The same 20,000-row limit applies in the external evaluator
and the PostgreSQL reader.

## Equivalent input changes

For a selective PostgreSQL page route, the query compiler supplies the fields decoded by the snapshot reader and the physical key columns. This includes inputs used for validation, ordering, filters and owner lookup. The adapter compares those inputs on both UPDATE images after writer hooks, before taking the epoch lock. A scaled field compares the effective value on each side using the precise column when present and the widened whole value times its factor otherwise.

For example, a page reading quantity 1 as 1000 milli-units stays current if the first fill stores 1000, a scanner repeats 1, or an extra audit column changes. A scanner writing 1 over 375 milli-units must invalidate even when the prior scanner display was already 1. Changing a parent reference still dirties both owners. Inserts, deletes and truncation retain their existing capture. Multiple bindings, broad table routes and inboxes retain their own policies.

Ledger page capture compares the full snapshot row. Root, key, route, ordinal and serialized JSON body must all agree before skipping an update. The decoder validates the entire body, so even a field omitted from the final projection can matter. Comparing serialized JSON also preserves numeric representation changes that JSONB equality can hide. The version counter alone does not feed this reader. The ledger still records each version and other subscribers keep their own event semantics.

The guarantee concerns equal input rows. A projected change can leave a particular ranked page unchanged and still require evaluation. No analysis of final result equality is assumed. Other adapters need equivalent source images and comparison semantics before they can elide work.

Initialization installs the derived plan. For an offline upgrade, load the target deployment, render `PostgresDeployment::page_capture_sql()` and apply the returned SQL in a transaction against the matching upgraded pin with publication stopped. Verify before resuming. The host accepts existing conservative and scale-only bindings. It rejects field lists or scaling rules that disagree with the deployment. Running `impact.sql` alone retains the standalone policy comparing all other columns. Keep writer intent and migration progress checks independent from publication.

## PostgreSQL transaction batching

The first relevant row takes the epoch lock before resolving owners. Its transaction ID marks the epoch for reuse by later row triggers in the same transaction. Each affected key is marked once per epoch. A broad change sets the full refresh fence even if selective edits precede or follow it. The writer lock stays held through commit. A publisher still checks the closing epoch. Independent writers cannot share this marker.

The deferred constraint trigger clears the marker before commit so no live transaction identity is exported in a normal checkpoint. This costs an additional epoch tuple update even for a single change. Savepoint rollback undoes both the marker and pending dirty keys. Immediate constraints can close the batch early and consume extra epochs without dropping changes. Retained inbox delivery has its own checkpoint protocol.

## PostgreSQL statement capture

The compiled installation uses separate AFTER INSERT, UPDATE and DELETE statement triggers with transition tables on selective physical sources and the routed entity ledger. Enrollment still runs per owner row. The existing TRUNCATE fence, broad physical capture and delegated inboxes remain separate.

For an update the trigger groups the old and new projected images by routing key and logical row. Each old row contributes minus one and each new row plus one. Groups with zero net weight cancel, including unchanged siblings in a mixed update. This retains multiplicity and both sides of a move without pairing rows by physical order. Insert and delete need only their respective image. Empty transitions leave the epoch alone.

The first query probes only immutable transition rows. For indirect routes it retains up to 131,072 distinct keys of at most 64 bytes each (8 MiB of payload plus array and executor overhead). If any key is too long or the count exceeds the cap, it discards the partial result for lookup purposes and runs the full delta again. The owner query always runs in a separate statement after the epoch fence so it sees current mappings.

All owner lookups pair equality in the parent column's native collation
with a byte-exact predicate. The former can use an ordinary parent index.
The latter prevents a case-insensitive or accent-insensitive comparison
from invalidating the wrong owner. The fallback groups the full delta by
binary key, then gives its output column the database default collation.
This lets the join adopt the parent's collation just as it does for
buffered keys. Hashing and index lookup then agree on the native comparison.

This PostgreSQL experiment offers a scalar-array predicate for one key or fewer than 5% of the estimated parent rows, and a join against the key list for denser batches or missing statistics. PostgreSQL chooses the physical access plan. The estimate affects performance only. It cannot tell clustered from scattered changes, and the threshold is a warehouse heuristic, not a storage contract. Direct and broad routes do not use the buffer.

Startup accepts the legacy row binding or a complete matching statement trio. Missing events, stale arguments, incorrect image aliases and mixed observers fail admission. To return to row capture while stopped, apply the current standalone `impact.sql` first in the same upgrade transaction. It removes the extra insert and delete observers. An archived row script alone cannot clean up newer observers.

Other adapters need equivalent atomic visibility, complete before and after images, rollback and serialization with owner edits before combining dependency resolution. No PostgreSQL trigger vocabulary is required in the application model.

## Standalone incremental pages

```lean
#eval Cohesive.Infra.exportPage app "picks" 1000 true
```

The `cohesive/incremental-page@1` envelope contains a verified application, a bounded ordered endpoint, a positive unit factor and the online conversion flag. It grants no database capabilities. A trusted host frames the export as an artifact and calls `PageEvaluator::bind(bytes, factor, observed)`. The binding checks the envelope, provider factor, mandatory guarantees, application and route before evaluating a snapshot. The adapter owns logical row mapping, admission against its live source, progress and serving. The endpoint must be a publishable ordered catalog view. This profile does not install command storage or start workers.

The SQLite and MongoDB warehouse pilots consume identical standalone bytes. The first uses keyed joins within a writer transaction. The second embeds one location per document, requires an indexed pending set and replaces a document only at its observed revision. A move must update both documents atomically. Neither adapter depends on a PostgreSQL connection. Existing PostgreSQL deployments may still use `bind_page` after their normal admission checks.

## Exact integer scaling

`Expr.scaleBy value factor` multiplies by a positive constant that fits a signed 64-bit integer. Lean evaluates over mathematical integers and lowers a checked operation. SMT uses constant multiplication in linear integer arithmetic. Rust checks intermediate results, preserving lazy branches. A failed scale aborts the page before progress can advance. The placement vocabulary distinguishes checked scaling from addition. Providers without a proven checked implementation must evaluate this operation in the interpreter or refuse placement. Older readers cannot execute the new expression tag. No general decimal division or rounding is implied.

## Correctness contract

| Required observation | Qualified PostgreSQL implementation | Other implementations must demonstrate |
| --- | --- | --- |
| One complete committed page | One committed statement per page over the ledger and external tables, with epoch revalidation before checkpoint | A consistent read version across all contributing keys, or versioned materialized inputs with a common barrier |
| Durable changes, including deletes | AFTER triggers and the source write commit or roll back together | Replayable source history or an atomic outbox with gap detection and recovery. A best-effort notification cannot establish completeness |
| Safe progress after lost acknowledgement | Locked epoch, durable dirty markers, retry before clearing progress | Conditional progress advance at the exact observed source version and fencing of stale writers |
| First enrollment and retirement | Durable key registry, including empty pages | Retain old membership or tombstones until all obsolete documents are replaced |
| Both sides of moves | OLD and NEW with owner lookup serialized by the epoch update | Pre-images or durable prior membership. Resolve child changes against a consistent owner version even across concurrent owner moves |
| Bounded lookup | Location, owner, child and routed ledger indexes | Key, range, secondary index or maintained inverse membership. Measure amplification at the provider, including derived storage |
| Exact quantity scale | Nullable bigint, widened integer fallback and checked i64 arithmetic | Exact signed range, integral validation, checked sums and equivalent comparison semantics. Preserve the difference between absent and zero |
| Scanner write intent | UPDATE OF records assignment of the same integer | A versioned writer command, field mask or equivalent observable intent at write time. A diff of identical before and after values loses the correction |
| Atomic corrections | Both representations under one row lock, with capture in that transaction | A conditional write or transaction covering the representations and durable change. Retry a version conflict from current values |
| Restartable batches | Commit at most 512 conditional conversions. A non-null precise value marks completion | Bound the transaction, guard against concurrent corrections and retry unfinished records. Never advance beyond skipped work without revisiting it |

## Deployment choices

* A different relational database may implement these guarantees with row versions, transaction logs, a transactional change table and keyset batches. Qualify isolation, collation, repeated assignments, lock waits and query plans independently. PostgreSQL trigger syntax, JSONB and SKIP LOCKED are implementation choices.
* A document or key-value database can co-locate the exact value, legacy rendering and revision. Per-item conditional writes cover that record only. For cross-partition moves, use an ordered durable change protocol and retained inverse membership, or materialize a complete versioned page input behind a consistent publication barrier. Independent latest reads with unrelated partition cursors do not establish a consistent page.
* The current scanner contract requires direct PostgreSQL writes. Replacing that source during rollout requires a compatible ingress or retaining PostgreSQL as the write authority. Redirecting only the serving destination does not move this boundary.

## Distinct authorities

The search destination must support complete keyed replacement including empty pages, reject obsolete attempts or provide equivalent serialization, acknowledge durable writes, and expose a stable serving binding across restart. Reader visibility is per page. No atomic multi-page switch or distributed source and destination transaction is assumed.

The [subscription publication](../Cohesive/Relations/Publication.lean) profile addresses checkpoint and extent ownership. It does not witness an external sink's visibility or a source's write-intent guarantees. [Feed guarantees](../Cohesive/Relations/Feed.lean) can witness image and replay properties for an individual input. They do not establish a common snapshot across inputs.

The warehouse qualification exercises PostgreSQL with Elasticsearch and an application-specific SQLite source with colocated pages. Another adapter needs independent recovery and concurrency tests, including retention expiry, partition movement and interrupted backfill. The PostgreSQL scan-entry allowance has no direct conversion into request units, billed reads or bytes. Report those separately alongside timing and observable correctness.

## Bounded coordination for colocated pages

The Rust host can run one bounded slice with the standalone evaluator.

```rust
let progress = PageSchedule::default().publish(&evaluator, &mut adapter).await?;
```

The host schedules the next invocation. A slice defaults to 512 acknowledged commits and three retries shared across all keys. Reaching the commit limit returns with `idle == false`. Only an empty acquisition reports idle. An arrival after that observation still requires another invocation. The same scheduling loop accepts one conditional maintenance batch at a time through `PageSchedule::run`.

A host that keeps its transaction local can write one async operation. A fresh attempt acquires a new snapshot, runs the admitted projection and returns the outcome of conditional persistence.

```rust
let report = PageSchedule::one().run(async || {
    let Some(mut site) = source.next_dirty().await? else { return Ok(None) };
    let revision = site.revision;
    site.page = evaluator.project("local", site.id.clone(), site.snapshot()?)?;
    site.dirty = false;
    source.replace_if_current(revision, site).await.map(Some)
}).await?;
```

Here `source` and `site` are adapter-owned types. For split acquisition and persistence the adapter can instead implement `PageSource` and `PageWriter`. Acquisition supplies a consistent snapshot and a single-use writer. A dropped writer leaves work pending. Committing replaces the entire page and acknowledges the observed work together. SQLite can retain a transaction while the evaluator runs. A document store can compare and swap a revision. Only a confirmed conflict permits automatic retry, which reacquires the next pending snapshot and evaluates it from scratch. There is no fairness guarantee across keys. Projection failures and ambiguous commits stop the slice. After a failure, inspect durable state before resuming. Previously acknowledged pages remain committed.

The bounds are Rust host policy. They limit work count, not elapsed time. Storage timeouts, capture, key ordering and durable progress belong to the provider. This contract assumes the page and its acknowledgement share an atomic boundary. The subscription authority retains its own checkpoint contract.

## External page delivery

A pass uses `PageSchedule::one()` with `PageBatch::deliver`. Its unit of progress is one source checkpoint across all selected keys. A pass carries the bounded key list, initial activation flag and a new monotonic attempt number. The provider supplies an owned transaction, projection, closing fence and durable checkpoint. The transaction passes through each projection and stays live through the closing fence, promotion and progress commit. Failure drops the transaction.

A `PageDestination` prepares a stable staging generation, acknowledges each complete replacement including empty pages, and promotes that generation idempotently. Elasticsearch verifies the generation, document identity, external version and shard result. Initial publication visits all keys. Incremental delivery skips clean keys after budgeting the complete list. A changed source epoch returns a conflict before promotion. An ambiguous acknowledgement ends that slice. The next worker poll rechecks durable progress and allocates a higher attempt number. Neither a conflict nor rollback undoes a document already visible at the destination. This permits replay and does not guarantee atomic visibility across documents.

The warehouse pilot uses PostgreSQL for the source and Elasticsearch for the destination. The destination interface does not grant a new source authority to an existing standalone SQLite or MongoDB deployment.
