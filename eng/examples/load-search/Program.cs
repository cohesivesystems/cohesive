using MongoDB.Driver;
using Npgsql;

// The example owns its disposable SQL tables and a fresh Mongo collection.
var connectionString = $"Host=127.0.0.1;Port={args[0].Split(':').Last()};Username=postgres;Password=local-example";
await using var database = NpgsqlDataSource.Create(connectionString);
await using var operators = NpgsqlDataSource.Create(connectionString + ";Pooling=false;Enlist=false");
await using var sql = await database.OpenConnectionAsync();
using var mongo = new MongoClient($"mongodb://{args[1]}/?directConnection=true&replicaSet=loadSearch");
var facilities = mongo.GetDatabase("example").GetCollection<Facility>($"facilities_{Guid.NewGuid():N}");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = deadline.Token;
await facilities.Database.CreateCollectionAsync(facilities.CollectionNamespace.CollectionName,
    new CreateCollectionOptions { ChangeStreamPreAndPostImagesOptions = new() { Enabled = true } },
    cancellationToken: ct);
await new NpgsqlCommand($"""
    create schema {LoadSearch.StorageSchema};
    create table loads(id text collate "C" primary key);
    create table stops(id text primary key, load_id text, facility_id text);
    create index on stops(load_id);
    insert into loads values ('a'),('b'),('c'),('d'),('e');
    insert into stops values ('1','a','f'),('2','b','f'),('3','c','f'),('4','d','missing');
    """, sql).ExecuteNonQueryAsync();
await facilities.InsertOneAsync(new("f", "Dock"));

var sync = new FacilitySync(sql, facilities, operators);
var view = sync.View;
await view.InitializeAsync(ct);
await sync.ProvisionAsync(ct);
// Reject dependency publication on the second page after its documents have been written.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_dependencies add constraint fail_second_page check (root <> 'c')
    """, sql).ExecuteNonQueryAsync();
try
{
    await view.BackfillAsync();
    throw new InvalidOperationException("Expected a rejected dependency write.");
}
catch (PostgresException e) when (e.ConstraintName == "fail_second_page") { }
await using (var committed = new NpgsqlCommand($"select array_agg(root order by root) from {LoadSearch.StorageSchema}.cohesive_root_documents", sql))
    Check((await committed.ExecuteScalarAsync()) is string[] roots && roots.SequenceEqual(["a", "b"]));
// A source write while the build is interrupted must reach the already scanned roots.
await facilities.UpdateOneAsync(f => f.Id == "f", Builders<Facility>.Update.Set(f => f.Name, "Renamed"),
    cancellationToken: ct);
await sql.CloseAsync();
await sql.OpenAsync();
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_dependencies drop constraint fail_second_page
    """, sql).ExecuteNonQueryAsync();
// Retry provisioning after a write. Resetting the token here would lose the rename.
sync = new FacilitySync(sql, facilities, operators);
await sync.ProvisionAsync(ct);
view = sync.View;
Check(await view.BackfillAsync() == 3);
Check(await view.GetAsync("e") is not null);
Check((await view.GetAsync("a"))!.Stops.Single().Name == "Dock");

// Fail inside the view transaction. Neither the document nor its position may advance.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.cohesive_root_dependencies add constraint reject_refresh check (false) not valid
    """, sql).ExecuteNonQueryAsync(ct);
await ExpectRejectedChange("reject_refresh");
Check((await view.GetAsync("a"))!.Stops.Single().Name == "Dock");
await new NpgsqlCommand($"alter table {LoadSearch.StorageSchema}.cohesive_root_dependencies drop constraint reject_refresh", sql)
    .ExecuteNonQueryAsync(ct);

// Rejecting the checkpoint must roll back even the completed document refresh.
await new NpgsqlCommand($"""
    alter table {LoadSearch.StorageSchema}.load_search_facilities add constraint reject_ack check (false) not valid
    """, sql).ExecuteNonQueryAsync(ct);
await ExpectRejectedChange("reject_ack");
Check((await view.GetAsync("a"))!.Stops.Single().Name == "Dock");
await sql.CloseAsync();
await sql.OpenAsync(ct);
await new NpgsqlCommand($"alter table {LoadSearch.StorageSchema}.load_search_facilities drop constraint reject_ack", sql)
    .ExecuteNonQueryAsync(ct);

// Acknowledge the replay, disconnect and queue another write before restarting.
await using (var replay = new FacilitySync(sql, facilities, operators).FollowAsync(ct).GetAsyncEnumerator())
    Check(await replay.MoveNextAsync() && replay.Current == 3);
foreach (var id in new[] { "a", "b", "c" })
    Check((await view.GetAsync(id))!.Stops.Single().Name == "Renamed");
await facilities.InsertOneAsync(new("missing", "New"), cancellationToken: ct);

// Pull one receipt at a time so the subscriber is suspended during explicit SQL delivery.
// Stream faults surface directly at the read that requested the change.
using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
await using var subscription = sync.FollowAsync(stop.Token).GetAsyncEnumerator();
// The first receipt must be the missing lookup, not the acknowledged rename.
await facilities.InsertOneAsync(new("irrelevant", "Other"), cancellationToken: ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 1);
Check(await subscription.MoveNextAsync() && subscription.Current == 0);

await new NpgsqlCommand("update stops set load_id = 'e' where id = '1'", sql).ExecuteNonQueryAsync();
Check(await view.ApplyAsync(new Stop("1", "a", "f"), new Stop("1", "e", "f")) == 2);
Check((await view.GetAsync("a"))!.Stops.Count == 0);
Check((await view.GetAsync("d"))!.Stops.Single().Name == "New");
Check((await view.GetAsync("e"))!.Stops.Single() == new Item("1", "Renamed"));
await facilities.ReplaceOneAsync(f => f.Id == "f", new Facility("f", "Moved"), cancellationToken: ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 3);
Check((await view.GetAsync("e"))!.Stops.Single().Name == "Moved");
await facilities.DeleteOneAsync(f => f.Id == "f", ct);
Check(await subscription.MoveNextAsync() && subscription.Current == 3);
Check((await view.GetAsync("e"))!.Stops.Single().Name is null);
await new NpgsqlCommand("delete from loads where id='b'", sql).ExecuteNonQueryAsync();
Check(await view.ApplyAsync(new Load("b"), null) == 1);
Check(await view.GetAsync("b") is null);

var rebuilt = LoadSearch.Bind(sql, facilities, "fresh", pageSize: 3, operatorDataSource: operators);
Check(await rebuilt.BackfillAsync() == 4);
foreach (var id in new[] { "a", "b", "c", "d", "e" })
    Check(System.Text.Json.JsonSerializer.Serialize(await view.GetAsync(id)) ==
          System.Text.Json.JsonSerializer.Serialize(await rebuilt.GetAsync(id)));
// An offline root deletion is reconciled by the next full scan, even without a change image.
await new NpgsqlCommand("delete from loads where id='d'", sql).ExecuteNonQueryAsync();
Check(await view.BackfillAsync() == 3);
await facilities.DeleteOneAsync(f => f.Id == "missing", ct);
Check(await view.GetAsync("d") is null && await subscription.MoveNextAsync() && subscription.Current == 0);
await stop.CancelAsync();
try
{
    await subscription.MoveNextAsync();
    throw new InvalidOperationException("Expected subscriber cancellation.");
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
Console.WriteLine("Passed rollback, resume, automatic facility capture, checkpoint replay, shared rename, missing insert, unrelated change, move, deletes and rebuild parity.");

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
