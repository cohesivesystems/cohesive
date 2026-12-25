using Cohesive.Adapters.MongoDB;
using Cohesive.Storage.Materialization;
using System.Security.Cryptography;
using Npgsql.Replication;
using Cohesive.Adapters.Postgres;
using MongoDB.Driver;
using Npgsql;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = deadline.Token;
// The example owns its disposable SQL tables and a fresh Mongo collection.
var connectionString = $"Host=127.0.0.1;Port={args[0].Split(':').Last()};Username=postgres;Password=local-example";
await using var database = NpgsqlDataSource.Create(connectionString);
await using var operators = NpgsqlDataSource.Create(connectionString + ";Pooling=false;Enlist=false");
await using var sql = await database.OpenConnectionAsync(ct);
using var mongo = new MongoClient($"mongodb://{args[1]}/?directConnection=true&replicaSet=loadSearch");
var facilities = mongo.GetDatabase("example").GetCollection<Facility>($"facilities_{Guid.NewGuid():N}");
await facilities.Database.CreateCollectionAsync(facilities.CollectionNamespace.CollectionName,
    new CreateCollectionOptions { ChangeStreamPreAndPostImagesOptions = new() { Enabled = true } },
    cancellationToken: ct);
await new NpgsqlCommand($"""
    create schema {LoadSearch.StorageSchema};
    create table loads(id text collate "C" primary key,
        constraint ck_loads_id_ascii check (octet_length(id) = length(id)));
    create table stops(id text collate "C" primary key, load_id text not null, facility_id text not null,
        constraint ck_stops_id_ascii check (octet_length(id) = length(id)));
    create table {LoadSearch.StorageSchema}.sql_positions (
        source text primary key, dependencies text not null, revision text not null, checkpoint text not null);
    alter table loads replica identity full;
    alter table stops replica identity full;
    create publication load_search_loads for table public.loads with (publish='insert, update, delete');
    create publication load_search_stops for table public.stops with (publish='insert, update, delete');
    create index on stops(load_id);
    insert into loads values ('a'),('b'),('c'),('d'),('e');
    insert into stops values ('1','a','f'),('2','b','f'),('3','c','f'),('4','d','missing');
    """, sql).ExecuteNonQueryAsync(ct);
await facilities.InsertOneAsync(new("f", "Dock"), cancellationToken: ct);

var view = LoadSearch.Bind(sql, facilities, operatorDataSource: operators);
await view.InitializeAsync(ct);
// Install slots before the first scan. The disposable deployment owns one key across reconnects.
var positionKey = RandomNumberGenerator.GetBytes(32);
foreach (var slot in new[] { "load_search_loads", "load_search_stops" })
{
    await using var create = new NpgsqlCommand("select pg_create_logical_replication_slot($1, 'pgoutput')", sql);
    create.Parameters.AddWithValue(slot);
    await create.ExecuteNonQueryAsync(ct);
}
var changes = await LoadSearchSync.BindAsync(database, facilities, Replication, positionKey, ct: ct);
await changes.ProvisionAsync(ct);
// Reject dependency publication on the second page after its documents have been written.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_dependencies add constraint fail_second_page check (root <> 'c')
    """, sql).ExecuteNonQueryAsync(ct);
try
{
    await view.BackfillAsync(ct);
    throw new InvalidOperationException("Expected a rejected dependency write.");
}
catch (PostgresException e) when (e.ConstraintName == "fail_second_page") { }
await using (var committed = new NpgsqlCommand($"select array_agg(root order by root) from {LoadSearch.StorageSchema}.cohesive_root_documents", sql))
    Check((await committed.ExecuteScalarAsync(ct)) is string[] roots && roots.SequenceEqual(["a", "b"]));
// A source write while the build is interrupted must reach the already scanned roots.
await new NpgsqlCommand("insert into loads values ('0')", sql).ExecuteNonQueryAsync(ct);
await facilities.UpdateOneAsync(f => f.Id == "f", Builders<Facility>.Update.Set(f => f.Name, "Renamed"),
    cancellationToken: ct);
await sql.CloseAsync();
await sql.OpenAsync(ct);
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_dependencies drop constraint fail_second_page
    """, sql).ExecuteNonQueryAsync(ct);
// Retry provisioning after a write. Resetting the token here would lose the rename.
await changes.ProvisionAsync(ct);
var sync = new FacilitySync(sql, facilities, operators);
view = sync.InitialView;
Check(await view.BackfillAsync(ct) == 3);
Check(await view.GetAsync("e", ct) is not null);
Check((await view.GetAsync("a", ct))!.Stops.Single().Name == "Dock");

// This load sorts behind the interrupted cursor. Only the retained WAL event can supply it.
Check(await view.GetAsync("0", ct) is null);
await using (var catchUp = changes.FollowSqlAsync(ct: ct).GetAsyncEnumerator())
{
    Check(await catchUp.MoveNextAsync() && catchUp.Current == (1, 0));
    Check(await view.GetAsync("0", ct) is not null);
    await using var duplicate = changes.FollowSqlAsync(ct: ct).GetAsyncEnumerator();
    try
    {
        await duplicate.MoveNextAsync();
        throw new InvalidOperationException("Expected a duplicate consumer rejection.");
    }
    catch (InvalidOperationException error) when (error.Message.Contains("already has a consumer", StringComparison.Ordinal)) { }
    await new NpgsqlCommand("delete from loads where id='0'", sql).ExecuteNonQueryAsync(ct);
    Check(await catchUp.MoveNextAsync() && catchUp.Current == (1, 0));
    Check(await view.GetAsync("0", ct) is null);
}

// Reject the document write. A rename retains its existing dependencies.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_documents add constraint reject_refresh check (false) not valid
    """, sql).ExecuteNonQueryAsync(ct);
await ExpectRejectedChange("reject_refresh");
Check((await view.GetAsync("a", ct))!.Stops.Single().Name == "Dock");
await new NpgsqlCommand($"alter table {LoadSearch.StorageSchema}.cohesive_root_documents drop constraint reject_refresh", sql)
    .ExecuteNonQueryAsync(ct);

// Rejecting the checkpoint must roll back even the completed document refresh.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.load_search_facilities add constraint reject_ack check (false) not valid
    """, sql).ExecuteNonQueryAsync(ct);
await ExpectRejectedChange("reject_ack");
Check((await view.GetAsync("a", ct))!.Stops.Single().Name == "Dock");
await sql.CloseAsync();
await sql.OpenAsync(ct);
await new NpgsqlCommand($"alter table {LoadSearch.StorageSchema}.load_search_facilities drop constraint reject_ack", sql)
    .ExecuteNonQueryAsync(ct);

// Acknowledge the replay, disconnect and queue another write before restarting.
await using (var replay = new FacilitySync(sql, facilities, operators).FollowAsync(ct).GetAsyncEnumerator())
    Check(await replay.MoveNextAsync() && replay.Current == 3);
foreach (var id in new[] { "a", "b", "c" })
    Check((await view.GetAsync(id, ct))!.Stops.Single().Name == "Renamed");
await facilities.InsertOneAsync(new("missing", "New"), cancellationToken: ct);
var lookup = facilities.Database.ById<Facility>(facilities.CollectionNamespace.CollectionName);
Check((await lookup(["f", "missing"], 1, ct)).Length == 1);
Check((await lookup(["f", "missing"], 2, ct)).Length == 2);

// Pull individual receipts to isolate each recovery boundary.
// Stream faults surface directly at the read that requested the change.
var display = sync.Register(f => f.DisplayName);
using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
await using var subscription = sync.FollowAsync(stop.Token).GetAsyncEnumerator();
// The first receipt must be the missing lookup, not the acknowledged rename.
await facilities.InsertOneAsync(new("irrelevant", "Other"), cancellationToken: ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 1);
Check(await subscription.MoveNextAsync() && subscription.Current == 0);

await using var beforeMove = new NpgsqlCommand("select pg_current_wal_insert_lsn()", sql);
var boundary = (NpgsqlTypes.NpgsqlLogSequenceNumber)(await beforeMove.ExecuteScalarAsync(ct))!;
await new NpgsqlCommand("update stops set load_id = 'e' where id = '1'", sql).ExecuteNonQueryAsync(ct);
// Reject the stop checkpoint after both roots were refreshed. Both must roll back.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.sql_positions add constraint reject_move
        check (source <> 'stops') not valid
    """, sql).ExecuteNonQueryAsync(ct);
try
{
    await using var failed = changes.FollowSqlAsync(ct: ct).GetAsyncEnumerator();
    await failed.MoveNextAsync();
    throw new InvalidOperationException("Expected stop checkpoint rejection.");
}
catch (PostgresException e) when (e.ConstraintName == "reject_move") { }
Check((await view.GetAsync("a", ct))!.Stops.Single().Id == "1");
Check((await view.GetAsync("e", ct))!.Stops.Count == 0);
await new NpgsqlCommand($"alter table {LoadSearch.StorageSchema}.sql_positions drop constraint reject_move", sql)
    .ExecuteNonQueryAsync(ct);

// Simulate a crash after the durable retry but before feedback. A new reader
// must settle that exact checkpoint and deliver the next transaction only.
var committedMove = await changes.Stops.CommitPageAsync(sql, view, ct);
Check(committedMove.Affected == 2 && committedMove.Pending is not null);
Check(!await MoveConfirmedAsync());
Check((await view.GetAsync("a", ct))!.Stops.Count == 0);
Check((await view.GetAsync("d", ct))!.Stops.Single().Name == "New");
Check((await view.GetAsync("e", ct))!.Stops.Single() == new Item("1", "Renamed"));
await facilities.ReplaceOneAsync(f => f.Id == "f", new Facility("f", "Moved"), cancellationToken: ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 3);
Check((await view.GetAsync("e", ct))!.Stops.Single().Name == "Moved");
await facilities.DeleteOneAsync(f => f.Id == "f", ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 3);
Check((await view.GetAsync("e", ct))!.Stops.Single().Name is null);
await new NpgsqlCommand("delete from loads where id='b'", sql).ExecuteNonQueryAsync(ct);
// Recreate the worker once to exercise recovery with no local replay history.
changes = await LoadSearchSync.BindAsync(database, facilities, Replication, positionKey, ct: ct);
await using var sqlChanges = changes.FollowSqlAsync(ct: ct).GetAsyncEnumerator();
var firstPass = sqlChanges.MoveNextAsync().AsTask();
Check((await view.GetAsync("e", ct))!.Stops.Single().Name is null);
Check(await firstPass && sqlChanges.Current == (1, 0));
Check(await view.GetAsync("b", ct) is null);
Check(await MoveConfirmedAsync());

// Separate slots converge by rereading current rows. No application change images.
await new NpgsqlCommand("""
    insert into loads values ('extra');
    insert into stops values ('5','extra','missing')
    """, sql).ExecuteNonQueryAsync(ct);
Check(await sqlChanges.MoveNextAsync() && sqlChanges.Current == (1, 1));
Check((await view.GetAsync("extra", ct))!.Stops.Single().Name == "New");
await new NpgsqlCommand("delete from stops where id='5'", sql).ExecuteNonQueryAsync(ct);
Check(await sqlChanges.MoveNextAsync() && sqlChanges.Current == (0, 1));
Check((await view.GetAsync("extra", ct))!.Stops.Count == 0);
await new NpgsqlCommand("delete from loads where id='extra'", sql).ExecuteNonQueryAsync(ct);
Check(await sqlChanges.MoveNextAsync() && sqlChanges.Current == (1, 0));
Check(await view.GetAsync("extra", ct) is null);

var rebuilt = LoadSearch.Bind(sql, facilities, "fresh", pageSize: 3, operatorDataSource: operators);
Check(await rebuilt.BackfillAsync(ct) == 4);
foreach (var id in new[] { "a", "b", "c", "d", "e" })
    Check(System.Text.Json.JsonSerializer.Serialize(await view.GetAsync(id, ct)) ==
          System.Text.Json.JsonSerializer.Serialize(await rebuilt.GetAsync(id, ct)));
// An offline root deletion is reconciled by the next full scan, even without a change image.
await new NpgsqlCommand("delete from loads where id='d'", sql).ExecuteNonQueryAsync(ct);
Check(await view.BackfillAsync(ct) == 3);
await facilities.DeleteOneAsync(f => f.Id == "missing", ct);
Check(await view.GetAsync("d", ct) is null && await subscription.MoveNextAsync() && subscription.Current == 0);
// Publish a projection using the same facility feed while the cursor is open.
Check(display.Revision != view.Revision);
Check(await display.BackfillAsync(ct) == 3);
await facilities.InsertOneAsync(new("f", "Legacy", "New sign"), cancellationToken: ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 2);
Check(ReferenceEquals(sync.InitialView, view));
Check((await display.GetAsync("e", ct))!.Stops.Single().Name == "New sign");

// The pinned SQL subscriber must not acknowledge the offline deletion under a stale projection.
try
{
    await sqlChanges.MoveNextAsync();
    throw new InvalidOperationException("Expected SQL subscriber revision rejection.");
}
catch (RootedViewRevisionChangedException e) when (e.PublishedRevision == display.Revision) { }
await using (var rebound = changes.FollowSqlAsync(f => f.DisplayName, ct).GetAsyncEnumerator())
    Check(await rebound.MoveNextAsync() && rebound.Current == (1, 0));
await using (var applied = new NpgsqlCommand($"""
    select revision from {LoadSearch.StorageSchema}.sql_positions where source='loads'
    """, sql))
    Check(await applied.ExecuteScalarAsync(ct) as string == display.Revision);

await stop.CancelAsync();
try
{
    await subscription.MoveNextAsync();
    throw new InvalidOperationException("Expected subscriber cancellation.");
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
// A registration after the first read belongs to the next subscription.
var stale = new FacilitySync(sql, facilities, operators);
Check(await stale.InitialView.BackfillAsync(ct) == 3);
await using (var rejected = stale.FollowAsync(ct).GetAsyncEnumerator())
{
    await facilities.InsertOneAsync(new("unused", "Unused"), cancellationToken: ct);
    Check(await rejected.MoveNextAsync() && rejected.Current == 0);
    var late = stale.Register(f => f.DisplayName);
    Check(await late.BackfillAsync(ct) == 3);
    await facilities.ReplaceOneAsync(f => f.Id == "f", new Facility("f", "Legacy", "Second sign"), cancellationToken: ct);
    try
    {
        await rejected.MoveNextAsync();
        throw new InvalidOperationException("Expected an unknown published revision.");
    }
    catch (RootedViewRevisionChangedException e) when (e.PublishedRevision == display.Revision) { }
}
Check((await display.GetAsync("e", ct))!.Stops.Single().Name == "New sign");
var restarted = new FacilitySync(sql, facilities, operators);
var resumedDisplay = restarted.Register(f => f.DisplayName);
await using (var resumed = restarted.FollowAsync(ct).GetAsyncEnumerator())
    Check(await resumed.MoveNextAsync() && resumed.Current == 2);
Check((await resumedDisplay.GetAsync("e", ct))!.Stops.Single().Name == "Second sign");

// Exercise the application path with ordinary writes only. A quiet MongoDB
// stream must yield control to the SQL slots, even when no root changed.
var interval = TimeSpan.FromMilliseconds(10);
using (var pause = CancellationTokenSource.CreateLinkedTokenSource(ct))
await using (var periodic = changes.FollowAsync(interval, f => f.DisplayName, pause.Token)
    .GetAsyncEnumerator())
{
    Check(await periodic.MoveNextAsync() && periodic.Current == (0, 0, null));
    await new NpgsqlCommand("""
        insert into loads values ('periodic');
        insert into stops values ('p', 'periodic', 'sign')
        """, sql).ExecuteNonQueryAsync(ct);
    Check(await periodic.MoveNextAsync() && periodic.Current == (1, 1, null));
    Check((await display.GetAsync("periodic", ct))!.Stops.Single().Name is null);
    await facilities.InsertManyAsync([new("empty", "Unused"), new("sign", "Legacy", "Platform")], cancellationToken: ct);
    Check(await NextFacilityAsync(periodic) == 0);
    // Leave the second event pending, even when both arrived in one batch.
    await pause.CancelAsync();
    try
    {
        await periodic.MoveNextAsync();
        throw new InvalidOperationException("Expected periodic cancellation.");
    }
    catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
}
await using (var periodic = changes.FollowAsync(interval, f => f.DisplayName, ct)
    .GetAsyncEnumerator())
{
    Check(await NextFacilityAsync(periodic) == 1);
    Check((await display.GetAsync("periodic", ct))!.Stops.Single().Name == "Platform");
}
var reference = LoadSearch.Bind(sql, facilities, "periodic-verification", operatorDataSource: operators,
    facilityName: f => f.DisplayName);
Check(await reference.BackfillAsync(ct) == 4);
foreach (var id in new[] { "a", "b", "c", "d", "e", "periodic" })
    Check(System.Text.Json.JsonSerializer.Serialize(await display.GetAsync(id, ct)) ==
          System.Text.Json.JsonSerializer.Serialize(await reference.GetAsync(id, ct)));

// Even a matching collection name cannot authorize a checkpoint with different dependencies.
await new NpgsqlCommand($"""
    update {LoadSearch.StorageSchema}.load_search_facilities set dependencies='incompatible'
    """, sql).ExecuteNonQueryAsync(ct);
await facilities.DeleteOneAsync(f => f.Id == "f", ct);
await using (var incompatible = changes.FollowAsync(interval, f => f.DisplayName, ct).GetAsyncEnumerator())
{
    try
    {
        await incompatible.MoveNextAsync();
        throw new InvalidOperationException("Expected an incompatible checkpoint.");
    }
    catch (InvalidOperationException error) when (error.Message.StartsWith("Missing or incompatible facility checkpoint", StringComparison.Ordinal)) { }
}
Check((await resumedDisplay.GetAsync("e", ct))!.Stops.Single().Name == "Second sign");

// One oversized transaction must fail without publishing or checkpointing a prefix.
var priorStopPosition = await StopPositionAsync();
await using (var oversized = new NpgsqlCommand("""
    insert into stops select 'batch-' || n, 'e', 'missing' from generate_series(1, $1) n
    """, sql))
{
    oversized.Parameters.AddWithValue(LoadSearchSync.TransactionLimit + 1);
    await oversized.ExecuteNonQueryAsync(ct);
}
try
{
    await using var overLimit = changes.FollowSqlAsync(f => f.DisplayName, ct).GetAsyncEnumerator();
    await overLimit.MoveNextAsync();
    throw new InvalidOperationException("Expected an oversized replication transaction.");
}
catch (PostgresLogicalReplicationException e) when (e.FailureKind == PostgresLogicalReplicationFailureKind.TransactionLimitExceeded) { }
Check(await StopPositionAsync() == priorStopPosition);
Check((await resumedDisplay.GetAsync("e", ct))!.Stops.Count == 1);

// Raising only the hard transaction limit must preserve the checkpoint and read the
// entire transaction in one pass even though it exceeds the preferred page budget.
var recovered = await LoadSearchSync.BindAsync(database, facilities, Replication, positionKey,
    transactionLimit: LoadSearchSync.TransactionLimit + 1, ct: ct);
await using (var bulk = recovered.FollowSqlAsync(f => f.DisplayName, ct).GetAsyncEnumerator())
    Check(await bulk.MoveNextAsync() && bulk.Current == (0, LoadSearchSync.TransactionLimit + 1));
Check(await StopPositionAsync() != priorStopPosition);
Check((await resumedDisplay.GetAsync("e", ct))!.Stops.Count == LoadSearchSync.TransactionLimit + 2);

// The previous consumers have stopped. Hand the two slots to a new partition before its first scan.
var target = LoadSearch.Bind(sql, facilities, "compiled", operatorDataSource: operators);
var facilityFeed = await MongoChangeFeed<Facility>.OpenAsync(facilities, f => f.Id, positionKey, ct);
RootedSubscription Subscribe(MongoChangeFeed<Facility> feed) => target.Subscribe(target.Synchronize()
    .From<Load>(new("loads"), recovered.Loads.Source, maximumItems: 32, maximumBytes: 1_000_000)
    .From<Stop>(new("stops"), recovered.Stops.Source, maximumItems: 32, maximumBytes: 1_000_000)
    .From<Facility>(new("facilities"), feed, maximumItems: 16, maximumBytes: 1_000_000));

var worker = Subscribe(facilityFeed);
await worker.ProvisionAsync(ct);
await target.BackfillAsync(ct);
Check((await target.GetAsync("periodic", ct))!.Stops.Single().Name is not null);
await facilities.UpdateOneAsync(f => f.Id == "sign", Builders<Facility>.Update.Set(f => f.Name, "Platform 4"),
    cancellationToken: ct);
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_checkpoints
    add constraint reject_stream check (feed <> 'facilities') not valid
    """, sql).ExecuteNonQueryAsync(ct);
try
{
    await worker.PollAsync(ct);
    throw new InvalidOperationException("Expected a rejected stream checkpoint.");
}
catch (PostgresException e) when (e.ConstraintName == "reject_stream") { }
Check((await target.GetAsync("periodic", ct))!.Stops.Single().Name != "Platform 4");
await new NpgsqlCommand($"alter table {LoadSearch.StorageSchema}.cohesive_root_checkpoints drop constraint reject_stream", sql)
    .ExecuteNonQueryAsync(ct);
var reopened = Subscribe(await MongoChangeFeed<Facility>.OpenAsync(facilities, f => f.Id, positionKey, ct));
Check(await reopened.PollAsync(ct) == 1);
Check((await target.GetAsync("periodic", ct))!.Stops.Single().Name == "Platform 4");
Check(await reopened.PollAsync(ct) == 0);
await facilities.InsertOneAsync(new("f", "Late"), cancellationToken: ct);
Check(await reopened.PollAsync(ct) == 2);
Check((await target.GetAsync("e", ct))!.Stops.Any(s => s.Name == "Late"));

await MongoFeedChecks.RunAsync(facilities, facilityFeed, positionKey, ct);

Console.WriteLine("Passed compiled three-feed replay, MongoDB page boundaries and collection replacement, periodic cross-store cancellation and resume, bulk transaction recovery, single-consumer enforcement, PostgreSQL replay and feedback recovery, revision cutover, missing binding recovery, rollback, resume, automatic facility capture, checkpoint replay, shared rename, missing insert, unrelated change, move, deletes and rebuild parity.");

static async Task<long> NextFacilityAsync(IAsyncEnumerator<(long Loads, long Stops, long? Facilities)> periodic)
{
    while (await periodic.MoveNextAsync())
    {
        Check(periodic.Current.Loads == 0 && periodic.Current.Stops == 0);
        if (periodic.Current.Facilities is long count)
            return count;
    }
    throw new InvalidOperationException("Periodic subscriber ended before facility delivery.");
}

async Task<string> StopPositionAsync()
{
    await using var command = new NpgsqlCommand($"""
        select checkpoint from {LoadSearch.StorageSchema}.sql_positions where source='stops'
        """, sql);
    return await command.ExecuteScalarAsync(ct) as string
        ?? throw new InvalidOperationException("Missing stop checkpoint.");
}

async Task<bool> MoveConfirmedAsync()
{
    await using var command = new NpgsqlCommand("""
        select confirmed_flush_lsn > $1 from pg_replication_slots where slot_name='load_search_stops'
        """, sql);
    command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.PgLsn, boundary);
    return await command.ExecuteScalarAsync(ct) as bool?
        ?? throw new InvalidOperationException("The stop replication slot disappeared.");
}

LogicalReplicationConnection Replication() => new(connectionString);

async Task ExpectRejectedChange(string constraint)
{
    await using var interrupted = new FacilitySync(sql, facilities, operators).FollowAsync(ct).GetAsyncEnumerator();
    try
    {
        await interrupted.MoveNextAsync();
        throw new InvalidOperationException($"Expected {constraint} to reject delivery.");
    }
    catch (PostgresException e) when (e.ConstraintName == constraint) { }
}

static void Check(bool condition)
{
    if (!condition)
        throw new InvalidOperationException("Load search invariant failed.");
}
