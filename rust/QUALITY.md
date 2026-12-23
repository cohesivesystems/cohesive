# Rust engineering notes

Start with the [repository quality model](../docs/quality/code-quality.md).
This review covers command handling, the native and browser dependency boundary,
and ordered projections. The rest of the runtime still needs separate workload
and failure testing.

## Command boundaries

The [C# CLI](../src/Cohesive.Cli/CliApplication.cs) builds a System.CommandLine
tree and feeds configuration through its host. The two Rust executables are
dedicated command tools. Unknown commands fail immediately. Clap derives help,
argument arity and value checks from the [SDK commands](src/bin/cohesive.rs)
and [runtime commands](src/bin/runtime/args.rs). Both use the same
[deployment commands](src/bin/shared/database.rs). Extend these declarations
and [process tests](tests/cli.rs) together. Keep admission, policy checks and
artifact semantics in the library so embedded callers get the same checks.

- `cohesive --help` and `cohesive-runtime --help` show the commands in that build.
  For nested operations, run e.g. `cohesive-runtime computation FILE --help`.
  No artifact is opened to generate help. Usage errors exit 2 and go to stderr.
  Execution errors exit 1. Help and version requests exit 0.
- With database support, supply both deployment and pins after the application
  to bind queries in `dev`, `run`, `stdio` or `resume`. Setup operations still
  require `COHESIVE_SETUP=1`. Credentials stay in host configuration.
- The SDK starts Tokio only for asynchronous work. Adapter commands processing
  JSON Lines reuse the input buffer and flush each response before waiting
  for another line. Keep that behavior for callers using bidirectional pipes.

| Cargo options | Included |
| --- | --- |
| Default | Host and both CLI tools |
| `--features databases` | Also PostgreSQL and SQLite |
| `--features mongodb` | Also MongoDB |
| `--no-default-features --features host` | Embedded host library without Clap |
| `--no-default-features --target wasm32-unknown-unknown --lib` | Browser core without the host or CLI |

For custom builds with defaults disabled, add `cli` explicitly to build the tools.
The parser uses derive, standard library, help, usage and error context. The lockfile
adds five packages. Use `cargo tree --locked -e normal` with each profile to
inspect the actual dependency cost. Review duplicate versions with `cargo tree -d`.
The lockfile dropped five packages by sharing SHA-2 0.11 across artifact
fingerprints, signed cursors and SQLx. The database profile still has two
versions each of getrandom and hashbrown through transitive dependencies.

[Fingerprint](src/plan/digest.rs) streams compact JSON into the library hasher
and renders the same lowercase hex used for existing artifacts and journals.
The caller still controls the exact prefix, record order and serialization.
For instance, a semantic frame hash sorts keys and a byte pin preserves
the original bytes. Verify both against persisted inputs when changing codecs.

## Ordered projections

[Lean's ordered view](../lean/Cohesive/Portable/Application.lean) specifies a
stable bag, optional descending priority, ascending UTF-16 ordinal text and
a limit before projection. As in the [C# interpreter](../src/Cohesive.Relations/Execution/RelationQueryInMemoryInterpreter.cs),
the limit applies to the ordered result. Any other projection of the same
collection must still see the source order.

[PageEvaluator](src/host/pages.rs) resolves the HTTP binding once and retains
the query and projection. PostgreSQL and standalone adapter bindings now share
that validation. Scheduling, retries and publication stay outside evaluation.
The artifact still names an endpoint. Supporting a materialization with no
API requires a portable query and projection reference in Lean, plus admission
tests covering both API and headless uses.

[View](src/plan/view.rs) sorts the full result stably when all rows are needed.
For a bounded prefix it first checks for sorted input, otherwise selects
the prefix and sorts just those indices. Original position breaks exact ties
even across the selection boundary. For n candidates and k selected rows,
unordered selection takes O(n + k log k) time and O(n) index storage.
This still requires the complete candidate snapshot. The differential test
compares every prefix to a stable reference, including duplicates, integer
extremes and text whose UTF-16 and UTF-8 orders differ.

## What to profile next

- The JSON Lines drivers read a complete line and reuse the largest buffer.
  Their existing result budgets do not bound the incoming line. Before using
  them with untrusted producers, define a transport input budget and test
  oversized records, error reporting and subsequent recovery.
- Page evaluation still decodes the adapter's JSON snapshot and encodes the
  result to check its byte limit. Measure allocation volume and end-to-end
  latency with realistic nested rows before changing the adapter interface.
  Preserve error ordering and the exact byte budget when replacing a codec.
- Keep publication I/O and query CPU measurements separate. Use the warehouse
  replay to test restart, concurrent updates and drift. A faster local sort
  says little about the time spent waiting on a destination or a writer.

## Reproducing measurements

Run from `rust/` with the same toolchain and features for both builds. Save
the two release executables from the comparison revision in a separate directory.
The CLI measurement checks stdout equality and includes process startup,
artifact loading and exit. The projection measurement excludes query execution,
database reads and publication.

```sh
bash package.sh
python3 bench/cli.py /path/to/baseline/bin target/release target
cargo test --release --locked --features databases --lib measure_ordered_projection -- --ignored --nocapture
```

For a pre-change projection baseline, copy only the ignored measurement test
into the old view test module. Run the same test binary several times per
revision, alternating order on an idle machine. Each test reports the median
of seven batches. Keep the full, already ordered and shuffled cases together.


## Local qualification

Compared `055921ac` with `0fde8f3c` on arm64 macOS with rustc 1.98.1.
Both native releases enabled `databases`. The runtime grew from 26,909,280 to
27,615,040 bytes. The SDK executable went from 23,837,424 to 23,658,176 bytes.
The release Wasm module went from 1,236,405 to 1,232,328 bytes.

The framed Fleet artifact matched byte for byte. Chrome matched 69 decisions
and 60 validation cases. PostgreSQL and SQLite each matched 1,514 Lean driver
observations and 1,759 aggregate observations. Recheck these boundaries after
changes to CLI packaging, fingerprints or projection semantics.

With a limit of 50, median projection times in µs over eight alternating
runs per revision were as follows. Each row includes projecting the selected
values into a JSON array.

| Candidates | Shuffled before | Shuffled after | Ordered before | Ordered after |
| ---: | ---: | ---: | ---: | ---: |
| 50 | 6.07 | 6.14 | 4.45 | 4.42 |
| 500 | 32.13 | 9.19 | 9.09 | 9.18 |
| 10,000 | 791.34 | 45.20 | 108.12 | 106.87 |

The benefit came from selecting a small prefix of an unordered bag. The
already ordered case still compares adjacent keys across the complete input.
Thirty warm launches per binary gave 4.30 → 4.04 ms for Fleet inspection and
4.32 → 4.52 ms for computation explanation. Treat small process differences
as local observations sensitive to machine load.

The isolated warehouse replay passed PostgreSQL to Elasticsearch cutover,
concurrent writers, online migration and the SQLite and MongoDB page checks.
Active publication used 13,235 reads and online migration used 19,339 reads,
each within the 48,000-read budget. Online migration retained 1,024 tickets.
These are correctness and work-budget checks. They do not measure the effect
of the projection change on service throughput.
