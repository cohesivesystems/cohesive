# Offline migration qualification

## Transfer and restart

`MigrationRun` validates its mapping, plan, cut and generation on construction. Its `MigrationTransferLimits` default to 1,000 roots and 100 roots per nonempty page. The page count defaults to the root budget, so single-root pages work. Lower any bound for tighter budgets. Raising a bound does not change adapter limits or qualify a larger deployment.

Transfer buffers the immutable projected pages before calling either writer or checkpoint store. Root, page, duplicate and unresolved-path failures leave a fresh generation empty. Memory scales with the retained payload and row count. The Cosmos writer independently checks its 4 KiB summary limit at write time. A provider error or cancellation can still leave an acknowledged prefix or partially written page.

Every checkpoint carries the total page count and a length-framed SHA-256 digest of the entire projection, including the pending suffix. Page order and membership matter. Within a page, keys sort ordinally and values use canonical observation JSON. Resume repeats preflight and compares the digest and acknowledged counts before skipping a page. Old count-only checkpoints cannot resume. The digest detects changes to projected data. It cannot attest to source columns outside the projection or authenticate a checkpoint. Keep the snapshot alive and persist checkpoints in a trusted store.

## Reproduction

`MigrationRunTests` exercises recovery without services. The Migration recovery workflow runs them alongside live PostgreSQL and Cosmos checks for affected pull requests. For machine-dependent benchmarks, select **qualify** on manual dispatch or set `COHESIVE_MIGRATION_QUALIFY=1` locally.

Run the Release tests in `src/Cohesive.Tests` with filter `FullyQualifiedName~MigrationRecoveryTests` and logger `console;verbosity=detailed`. Supply `COHESIVE_POSTGRES_TEST_CONNECTION_STRING` for a disposable PostgreSQL database and `COHESIVE_MIGRATION_EMULATOR` for an HTTPS loopback Cosmos emulator. Each fixture owns temporary PostgreSQL tables on one connection and creates its own emulator database. Cleanup failures are logged separately because some emulator builds return HTTP 500 on deletion. Use a disposable emulator and remove it after the run. The test client uses the emulator key and disables rate-limit retries. Any throttling that reaches the client fails the run.

The fixture supplies roots from an ordered scan at repeatable read. Each page has at most 100 roots. PostgreSQL checks the projected schema in one catalog batch and executes the compiled statements in a second batch. A separate scan of the three source tables in that same transaction feeds the reference evaluator. The target readback enumerates the whole generation under exclusive writer ownership. The interruption test retains the transaction and last acknowledged checkpoint, reopens the checkpoint’s generation with a fresh Cosmos client, then replays the page after a successful create and before checkpoint publication. A lost transaction requires a new cut and generation. The caller must persist checkpoints atomically and scope them to one run with a stable page order.

The timing test warms each distribution and runs three 1,000-order trials with fresh generations. Each phase must complete in 60 seconds with at most 128 MiB of sampled managed heap growth. Request charges come from provider responses. Local observations depend on the emulator and host. Managed service qualification requires the deployment described in the [design](relation-data-migrations.md).

## Local observations

PostgreSQL 16 Alpine and the vnext-preview emulator ran on loopback with short synthetic records. Three trials per distribution produced the ranges below. These numbers include client and provider time. Emulator request units have limited predictive value for a provisioned service.

| 1,000 roots | Transfer | Reference and readback | Peak sampled growth across phases |
| --- | --- | --- | --- |
| Shared customer | 2.053–2.389 s | 0.056–0.150 s | 15.2 MiB |
| Distinct customers | 1.910–2.449 s | 0.056–0.117 s | 7.9 MiB |

Each trial reported 1,000 emulator write units and 11 read units. The recovery scenario injected an interruption after write 101, resumed from the first 100 acknowledged roots and matched all 101 keys and values.

## Partitioned comparison

Run `PartitionedMigrationTests` in isolation in Release with `COHESIVE_MIGRATION_SCALE=1` for the near-4-KiB profile. This compares 100,000 synthetic keys and canonical values in opposing orders. The small skew fixture forces more than eight runs into one bucket by reducing the sort buffer. The remaining fixtures cover missing, extra, swapped and duplicate rows, spill exhaustion, interrupted enumeration and resumption after bucket 79.

Create one `PartitionedMigration` per `MigrationRun` and dispose it after verification. Supply complete reference and candidate streams through `VerifyAsync`. Callers must retain the same snapshot, exclude concurrent candidate mutations, and propagate source gaps or incomplete enumeration as errors. Pass the explicit maximum to the Cosmos scan when verifying more than 1,000 items. The offline transfer limit remains 1,000 roots.

The verifier caps each side at 100,000 rows. It hashes strict UTF-8 keys to select one of 256 buckets, sorts under a 32 MiB estimated record budget and merges up to eight runs per side at a time. The 4 GiB spill limit counts live file contents. Checksums cover each chunk. Full key/value comparison emits a receipt for each bucket, including empty buckets. The verifier holds sealed chunk manifests and completed bucket receipts in process. A retry on that instance reads only unfinished sides and reuses sealed sides. Disposal releases temporary files. Process loss requires a new verifier and fresh scans.

On the local host the near-4-KiB comparison ran in 4.91 seconds with 245,158,416 bytes of sampled managed growth using per-record memory streams. Writing the framed key and value directly to the file and hash took 4.40 seconds with 188,407,480 bytes of growth in the subsequent run. These single-run observations include local file I/O and synthetic input generation.
