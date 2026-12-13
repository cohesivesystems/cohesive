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
