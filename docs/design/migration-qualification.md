# Offline migration qualification

Run the Release tests in `src/Cohesive.Tests` with filter `FullyQualifiedName~MigrationRecoveryTests` and logger `console;verbosity=detailed`. Supply `COHESIVE_POSTGRES_TEST_CONNECTION_STRING` for a disposable PostgreSQL database and `COHESIVE_MIGRATION_EMULATOR` for an HTTPS loopback Cosmos emulator. Each fixture owns temporary PostgreSQL tables on one connection and creates its own emulator database. Cleanup failures are logged separately because some emulator builds return HTTP 500 on deletion. Use a disposable emulator and remove it after the run. The test client uses the emulator key and disables rate-limit retries. Any throttling that reaches the client fails the run.

The fixture supplies roots from an ordered scan at repeatable read. Each page has at most 100 roots. PostgreSQL checks the projected schema in one catalog batch and executes the compiled statements in a second batch. A separate scan of the three source tables in that same transaction feeds the reference evaluator. The target readback enumerates the whole generation under exclusive writer ownership. The interruption test retains the transaction and last acknowledged checkpoint, reopens the checkpoint’s generation with a fresh Cosmos client, then replays the page after a successful create and before checkpoint publication. A lost transaction requires a new cut and generation. The caller must persist checkpoints atomically and scope them to one run with a stable page order.

The timing test warms each distribution and runs three 1,000-order trials with fresh generations. Each phase must complete in 60 seconds with at most 128 MiB of sampled managed heap growth. Request charges come from provider responses. Local observations depend on the emulator and host. Managed service qualification requires the deployment described in the [design](relation-data-migrations.md).

## Local observations

PostgreSQL 16 Alpine and the vnext-preview emulator ran on loopback with short synthetic records. Three trials per distribution produced the ranges below. These numbers include client and provider time. Emulator request units have limited predictive value for a provisioned service.

| 1,000 roots | Transfer | Reference and readback | Peak sampled growth across phases |
| --- | --- | --- | --- |
| Shared customer | 2.351–2.722 s | 0.055–0.132 s | 12.4 MiB |
| Distinct customers | 2.165–2.755 s | 0.056–0.061 s | 8.0 MiB |

Each trial reported 1,000 emulator write units and 11 read units. The recovery scenario injected an interruption after write 101, resumed from the first 100 acknowledged roots and matched all 101 keys and values.
