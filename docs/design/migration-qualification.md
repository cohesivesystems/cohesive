# Offline migration qualification

Run the Release tests in `src/Cohesive.Tests` with filter `FullyQualifiedName~MigrationRecoveryTests` and logger `console;verbosity=detailed`. Supply `COHESIVE_POSTGRES_TEST_CONNECTION_STRING` for a disposable PostgreSQL database and `COHESIVE_MIGRATION_EMULATOR` for an HTTPS loopback Cosmos emulator. Each fixture owns temporary PostgreSQL tables on one connection and creates and deletes its own emulator database. The test client uses the emulator key and disables rate-limit retries. Any throttling that reaches the client fails the run.

The fixture supplies roots from an ordered scan at repeatable read. Each page has at most 100 roots. A separate scan of the three source tables in that same transaction feeds the reference evaluator. The target readback enumerates the whole generation under exclusive writer ownership. The interruption test retains the transaction and last acknowledged checkpoint, then replays the page after a successful create and before checkpoint publication. A lost transaction requires a new cut and generation. The caller must persist checkpoints atomically and scope them to one run with a stable page order.

The timing test warms each distribution and runs three 1,000-order trials with fresh generations. Each phase must complete in 60 seconds with at most 128 MiB of sampled managed heap growth. Request charges come from provider responses. Local observations depend on the emulator and host. Managed service qualification requires the deployment described in the [design](relation-data-migrations.md).

## Local observations

PostgreSQL 16 Alpine and the vnext-preview emulator ran on loopback with short synthetic records. Three trials per distribution produced the ranges below. These numbers include client and provider time. Emulator request units have limited predictive value for a provisioned service.

| 1,000 roots | Transfer | Reference and readback | Peak sampled growth across phases |
| --- | --- | --- | --- |
| Shared customer | 1.731–1.856 s | 0.051–0.127 s | 8.0 MiB |
| Distinct customers | 1.700–1.745 s | 0.058–0.063 s | 8.8 MiB |

Each trial reported 1,000 emulator write units and 11 read units. The recovery scenario injected an interruption after write 101, resumed from the first 100 acknowledged roots and matched all 101 keys and values.
