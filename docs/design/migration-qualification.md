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

Create one `PartitionedMigration` per run. Keep the same source snapshot, prevent concurrent changes to the candidate, and let source gaps or incomplete enumeration fail the scan. Pass an explicit maximum to the Cosmos scan for more than 1,000 items. This larger verification profile leaves the default offline transfer ceiling at 1,000 roots.

| State | Next call |
| --- | --- |
| New verifier or reference enumeration failed | `VerifyAsync(reference, candidate)` with both full streams |
| Reference sealed, candidate enumeration failed | `ResumeAsync(candidate)` with the full candidate stream |
| Both scans sealed, comparison interrupted | `ResumeAsync()` without replacement streams |
| Complete or a different scope is needed | Dispose and create a new verifier |

The verifier rejects replacement streams for sealed inputs. Completed buckets retain their evidence in process. A callback runs after a bucket is recorded. If the callback throws, resumption starts with the next unfinished bucket. Process loss requires fresh scans.

Handle `MigrationVerificationException.Reason` directly. `Mismatch` and `DuplicateIdentity` identify data failures. `RowLimit`, `FieldLimit` and `SpillLimit` identify resource bounds. `CorruptChunk` means invalid framing, length, UTF-8 or checksum. Discard a corrupt workspace and rescan. Provider I/O errors and cancellation propagate separately.

The verifier allows 100,000 rows per side and 4 KiB each for the strict UTF-8 key and canonical JSON value. It partitions by the first SHA-256 byte of the key and sorts under a 32 MiB estimated record budget. Each merge opens at most eight input runs per side. The 4 GiB spill ceiling counts live file payloads including replacements. A completed merge replaces its inputs before their deletion. Files are hashed during decoding. A bucket yields evidence only after both streams are exhausted, checksums pass and every key and value matches. All 256 buckets, including empty buckets, contribute to the final receipt.

Failed scans and writes preserve their original exception if chunk deletion also fails. Retired files leave active spill accounting immediately, and the verifier retries pending deletions before allocating more space. A persistent filesystem error blocks the retry with the underlying I/O or permissions error.

Disposal closes the verifier to new work. If a call is active, it finishes normally and then releases the workspace. Use the cancellation token to stop a call early. After the call and disposal finish, inspect `CleanupFailure` for a workspace deletion error and call `Dispose()` again to retry. At application startup, call `PartitionedMigration.SweepAbandoned()` on a local filesystem that enforces exclusive file sharing. It reclaims marked workspaces whose leases can be acquired and skips active, unmarked, or unfamiliar directories. Legacy unmarked directories need separate operator cleanup. Spill contains plaintext candidate and reference records. Use private temporary storage suitable for those data.

### Qualification

Ordinary tests compare 1,024 rows in reverse order and cover all 256 buckets. They also cover corrupt frames and values, duplicate keys on each side, oversized fields, spill exhaustion, retries and cleanup. The 100,001-row rejection test and the 100,000-row comparison require `COHESIVE_MIGRATION_SCALE=1`. Run the comparison by itself to isolate memory sampling.

```sh
COHESIVE_MIGRATION_SCALE=1 dotnet test src/Cohesive.Tests -c Release \
  --filter FullyQualifiedName~Qualify_near_limit_values_in_isolation --logger 'console;verbosity=detailed'
```

The isolated test compares 100,000 records per side with near-4-KiB values. Its gates are 15 minutes elapsed and 256 MiB of sampled process-wide managed heap growth. The timer samples every 10 ms and can miss short-lived peaks.

On the same local host, 650 keys in bucket 42 with 3,500 padding characters and a 32 KiB sort buffer produced the following results. Read volume counts logical file bytes consumed by the verifier. Peak spill counts live file payload, excluding filesystem metadata.

| Implementation | Peak spill bytes | Chunk bytes read |
| --- | ---: | ---: |
| Retained merge levels and separate checksum pass | 13,730,220 | 27,460,440 |
| Incremental replacement and inline checksums | 5,964,078 | 11,860,730 |

The isolated near-limit run completed locally in 4.32 seconds with 198,865,832 bytes of sampled managed growth. This single observation includes synthetic input generation and local file I/O.
