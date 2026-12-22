# External page publication and online corrections

[PageSource.lean](../Cohesive/Relations/PageSource.lean) reports source requirements for a deployment. Call `deployment.pageSourceNeeds true` during a mixed-writer rollout. A scaled read by itself does not say that old scanners still run. Compare evidence from **one configured authority** with `deployment.missingPageSourceGuarantees evidence true`. Use `deployment.bindPageSource evidence true` for admission. The Lean generator emits the same requirement matrix into Rust. Each adapter supplies observations from trusted host code, never from the model. Capability admission checks coverage. It cannot prove the correctness of an implementation.

The normal PostgreSQL connection checks the reader profile. `connect_online` adds mandatory migration evidence from the host before a connection can serve legacy and precise writers together. The migration operator must explicitly choose this mode. Live qualification still checks source columns and capture. The host owns verification of writer hooks and backfill. A scaled reader alone cannot make those guarantees.

For application-owned snapshot sources, `bind_page` consumes the checked deployment and returns a `PageEvaluator` only on successful admission. The adapter supplies named, typed rows from one consistent partition and owns progress, retries and serving. The evaluator executes the declared relation and ordered view. The current extraction entry point still uses the PostgreSQL deployment envelope, so this does not deploy the command ledger on a second backend.

## Exact integer scaling

`Expr.scaleBy value factor` multiplies by a positive constant that fits a signed 64-bit integer. Lean evaluates over mathematical integers and lowers a checked operation. SMT uses constant multiplication in linear integer arithmetic. Rust checks intermediate results, preserving lazy branches. A failed scale aborts the page before progress can advance. The placement vocabulary distinguishes checked scaling from addition. Providers without a proven checked implementation must evaluate this operation in the interpreter or refuse placement. Older readers cannot execute the new expression tag. No general decimal division or rounding is implied.

## Correctness contract

| Required observation | Qualified PostgreSQL implementation | Other implementations must demonstrate |
| --- | --- | --- |
| One complete committed page | One statement in a fenced transaction over the ledger and external tables | A consistent read version across all contributing keys, or versioned materialized inputs with a common barrier |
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
