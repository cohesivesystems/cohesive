# Atomic changes across mapped PostgreSQL rows

Prepare existing-row changes once at startup. For a registration with transition receipts,
use PrepareStateOnlyTransition only for operations that require no receipt or replay.
Keep receipt-backed operations on their repository. History, outbox attachments and
emitted interactions require a different binding. Use a typed row address when you pass a key pair around.
`PostgresRowAddress` rejects blank partitions and uninitialized entity identities at
construction and on `with` updates. Like any struct, it can still be zero-initialized.
`ApplyAsync` rejects a default address before looking up a row.
The string overload remains available with `partition:` first and `id:` second.

For example, swapping `partition: "north", id: "sku"` into `partition: "sku", id: "north"`
still compiles. If the reversed pair exists the command acts on that row. Otherwise the
command returns null. The adapter never tries a second lookup. The host must authorize
the partition independently of the subject ID.

For transactional creation, repository binding and protected reads, use the `atomic-service` example.
This example moves units between distinct accounts using an adjustment transition with a signed Delta input.

```csharp
using Cohesive.Adapters.Postgres;
using Cohesive.Model;
using Cohesive.Transitions.IR;

var adjust = storage.PrepareTransition(account, move);
var transferred = await storage.InTransactionAsync(async tx =>
{
    var source = new PostgresRowAddress("scope", new EntityId("a"));
    var debit = await adjust.ApplyAsync(tx, ctx, source, input: new Delta(-2), invocation: new("debit"));
    if (debit is not { Kind: TransitionDecisionKind.Applied }) return false;

    var destination = new PostgresRowAddress("scope", new EntityId("b"));
    var credit = await adjust.ApplyAsync(tx, ctx, destination, input: new Delta(2), invocation: new("credit"));
    if (credit is not { Kind: TransitionDecisionKind.Applied })
        throw new InvalidOperationException("Credit failed");
    return true;
});
```

ApplyAsync locks the current row by partition and ID. Missing returns null. Read result.Kind,
.State and .Outcome directly. A typed reader from storage.Query can share tx via ReadAsync(tx, input).
For a decision based on mutable fields, use the locked transition state, even if you queried earlier.
Run operations sequentially. Returning normally commits, including returning a rejection. Throw to
undo prior writes. For competing transfers use a consistent lock order or handle deadlock retries.

The host owns authorization, operation context, unique activation IDs and retry semantics.
The labels above are for a single invocation. IDs alone do not deduplicate requests.
For machine-bound retries see machine-replay.md in Cohesive.Transitions.

## Run with a receipt-backed registration

Use a .NET 10 console project referencing Cohesive.Adapters.Postgres. Set
COHESIVE_POSTGRES_TEST_CONNECTION_STRING to a disposable PostgreSQL database.
This example creates a receipt table and a uniquely named product table and
drops both afterwards. The keyed read has explicit row and byte limits.
The debit guards available units under lock. The credit can fail after the
first change, so it throws to abort the transaction. Repeating a successful
transfer requires an application-level idempotency policy.

```csharp
using Cohesive.Adapters.Postgres;
using Cohesive.Prelude;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.IR;
using Npgsql;

await using var db = NpgsqlDataSource.Create(
    Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
var table = "demo_" + Guid.NewGuid().ToString("N");
var accounts = new DomainModelBuilder().Entity<Account>("demo/account");
var move = accounts.Transition<Delta, bool>(new("demo/adjust"), new("1"), t => t
    .Requires((s, d) => s.Units + d.Units >= 0, (_, _) => false)
    .Set(s => s.Units, (s, d) => s.Units + d.Units).Return(true));
var mappings = PostgresPersistenceBindings.Define(new("demo"), b => b
    .Entity(accounts, PostgresEntityRepositoryMapping.For(accounts).Table("public", table)
        .Identity(a => a.Id, "id").Partition(a => a.Tenant, "tenant").Column(a => a.Units, "units").Build())
    .TransitionReceipts(new("public", table + "_receipts", "scope"),
        PostgresSchemaInitialization.CreateIfMissing));
try
{
    await using var setup = db.CreateCommand($"""
        CREATE TABLE {table}(id text, tenant text, units integer, observation_version bigint NOT NULL,
            PRIMARY KEY(tenant,id));
        INSERT INTO {table} VALUES ('a','scope',2,0),('b','scope',0,0);
        """);
    await setup.ExecuteNonQueryAsync();
    var storage = mappings.Bind(db, "demo");
    var receipts = await mappings.PrepareReceiptsAsync(db);
    var repository = storage.Repository(accounts, transitionReceipts: receipts);
    var adjust = storage.PrepareStateOnlyTransition(accounts, move);
    var read = storage.Query(new Balances(accounts).ById, maximumRows: 2, maximumBytes: 4096);
    var context = OperationContext.Create();
    var ok = await storage.InTransactionAsync(async tx =>
    {
        var balance = await read.ReadAsync(tx, "a");
        if (balance.Length != 1) return false;
        var debit = await adjust.ApplyAsync(tx, context, partition: "scope", id: "a",
            input: new(-2), invocation: new("debit"));
        if (debit is not { Kind: TransitionDecisionKind.Applied }) return false;
        var credit = await adjust.ApplyAsync(tx, context, partition: "scope", id: "b",
            input: new(2), invocation: new("credit"));
        if (credit is not { Kind: TransitionDecisionKind.Applied })
            throw new InvalidOperationException("Credit rejected");
        return true;
    });
    Console.WriteLine(ok && (await read.ReadAsync("b")).Single().Units == 2);
}
finally
{
    await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}, {table}_receipts");
    await drop.ExecuteNonQueryAsync();
}

public sealed record Account(string Id, string Tenant, int Units);
public sealed record Delta(int Units);
public sealed class Balances : QueryModel
{
    public Balances(DomainEntity<Account> accounts)
    {
        ById = Queries.WithInput<string>("id").Array("demo/by-id", (q, id) =>
            q.Source(accounts).Where(a => a.Id == id.Value && a.Tenant == "scope")
                .Select(a => new Account(a.Id, a.Tenant, a.Units)));
    }
    public RelationQuery<string, Account[]> ById { get; }
}
```

## Relation writes

Use the [same relation plan](../../Cohesive.Transitions/relation-writes.md)
on every host. Run `PostgresRelationWriter<Booking, Booking, bool>.InstallAsync(db)`
once during deployment. The versioned table in public stores JSONB observations.
Use a distinct, stable scope per independent store.

```csharp
var writer = new PostgresRelationWriter<Booking, Booking, bool>("hotel-7", plan, empty);
await using var connection = await db.OpenConnectionAsync(ct);
await using var tx = await connection.BeginTransactionAsync(ct);
await writer.PutAsync(tx, Rooms, "R", new Room("R", true), ct);
var decision = await writer.ExecuteAsync(tx, "book", "A", request, invocation, ct);
// Persist any receipts and accepted effects in this same transaction.
await tx.CommitAsync(ct);
```

Use READ COMMITTED. Each operation takes a shared scope lock compatible
with other keyed writers and conflicting with the older exclusive scope gate.
It locks the row identity before reading, including when creating a row.
The writer derives further advisory locks from the frozen plan.

- A replacement protects the old and new values of every indexed field
  used by any command on this source. Moving a booking from R to S protects
  both rooms until commit or rollback.
- A lookup takes a shared lock on the probe key. Two bookings can read the
  same fact concurrently. A change to that fact must wait. An exclusion
  that writes the same key takes the stronger exclusive lock directly,
  even for a first claim with no matching row.
- A scan takes an exclusive source lock. All mutations take at least a
  shared lock on the source they change, so a scan cannot miss a concurrent
  insert. Scope, row, source and bucket locks last until transaction end.

One operation orders its source and bucket locks before checking predicates
in fresh statements. Keep transactions short. Multiple operations in one
transaction can acquire locks in a different order or require upgrades.
Retry the entire transaction on a PostgreSQL deadlock (40P01). Hash
collisions can add contention. Every host must use the same plan and
participate in this protocol. Quiesce writers before changing the rules.
External SQL writes bypass the invariants.

Put the equality first when it is safe to do so. For example,
`a.Room == b.Room && a.Active && b.Active` selects a room bucket.
Writing `a.Active && b.Active && a.Room == b.Room` scans the source
because the compiler preserves short-circuit evaluation and errors.
Inspect `rule.Correlation.Equality` to see whether a key was derived.
Null and non-string probes still scan.

A leading string equality produces a parameterized JSONB containment probe
eligible for the GIN index. The indexed JSON path includes scope and
source ahead of each payload field, so the same room in another hotel
gets a different index key. Run InstallAsync during a maintenance window
to build the scoped index and retire the original payload-only index. The interpreter checks the complete predicate
including any interval conditions. Other predicates can scan the set.
Use JSONB-compatible rows and the same schema and rules throughout a scope.
The adapter does not migrate snapshots, deduplicate commands or deliver events.
Roll back after errors. Treat an accepted result as provisional until commit.
