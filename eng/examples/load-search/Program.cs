using MongoDB.Driver;
using Npgsql;

// The example owns its disposable SQL tables and a fresh Mongo collection.
var connectionString = $"Host=127.0.0.1;Port={args[0].Split(':').Last()};Username=postgres;Password=local-example";
await using var database = NpgsqlDataSource.Create(connectionString);
await using var operators = NpgsqlDataSource.Create(connectionString + ";Pooling=false;Enlist=false");
await using var sql = await database.OpenConnectionAsync();
using var mongo = new MongoClient($"mongodb://{args[1]}");
var facilities = mongo.GetDatabase("example").GetCollection<Facility>($"facilities_{Guid.NewGuid():N}");
await new NpgsqlCommand("""
    create table loads(id text collate "C" primary key);
    create table stops(id text primary key, load_id text, facility_id text);
    create index on stops(load_id);
    insert into loads values ('a'),('b'),('c'),('d'),('e');
    insert into stops values ('1','a','f'),('2','b','f'),('3','c','f'),('4','d','missing');
    """, sql).ExecuteNonQueryAsync();
await facilities.InsertOneAsync(new("f", "Dock"));

var view = LoadSearch.Bind(sql, facilities, operatorDataSource: operators);
await view.InitializeAsync();
// Reject dependency publication on the second page after its documents have been written.
await new NpgsqlCommand("""
    alter table public.cohesive_root_dependencies add constraint fail_second_page check (root <> 'c')
    """, sql).ExecuteNonQueryAsync();
try
{
    await view.BackfillAsync();
    throw new InvalidOperationException("Expected a rejected dependency write.");
}
catch (PostgresException e) when (e.ConstraintName == "fail_second_page") { }
await using (var committed = new NpgsqlCommand("select array_agg(root order by root) from public.cohesive_root_documents", sql))
    Check((await committed.ExecuteScalarAsync()) is string[] roots && roots.SequenceEqual(["a", "b"]));
await sql.CloseAsync();
await sql.OpenAsync();
await new NpgsqlCommand("""
    alter table public.cohesive_root_dependencies drop constraint fail_second_page
    """, sql).ExecuteNonQueryAsync();
view = LoadSearch.Bind(sql, facilities, operatorDataSource: operators);
Check(await view.BackfillAsync() == 3);
Check(await view.GetAsync("e") is not null);
var old = new Facility("f", "Dock");
var renamed = new Facility("f", "Renamed");
await facilities.ReplaceOneAsync(f => f.Id == "f", renamed);
Check(await view.ApplyAsync(old, renamed) == 3);
foreach (var id in new[] { "a", "b", "c" })
    Check((await view.GetAsync(id))!.Stops.Single().Name == "Renamed");
var added = new Facility("missing", "New");
await facilities.InsertOneAsync(added);
Check(await view.ApplyAsync(null, added) == 1);
Check(await view.ApplyAsync(null, new Facility("irrelevant", "Other")) == 0);

await new NpgsqlCommand("update stops set load_id = 'e' where id = '1'", sql).ExecuteNonQueryAsync();
Check(await view.ApplyAsync(new Stop("1", "a", "f"), new Stop("1", "e", "f")) == 2);
Check((await view.GetAsync("a"))!.Stops.Count == 0);
Check((await view.GetAsync("d"))!.Stops.Single().Name == "New");
Check((await view.GetAsync("e"))!.Stops.Single() == new Item("1", "Renamed"));
await facilities.DeleteOneAsync(f => f.Id == "f");
Check(await view.ApplyAsync(renamed, null) == 3);
Check((await view.GetAsync("e"))!.Stops.Single().Name is null);
await new NpgsqlCommand("delete from loads where id='b'", sql).ExecuteNonQueryAsync();
Check(await view.ApplyAsync(new Load("b"), null) == 1);
Check(await view.GetAsync("b") is null);
Check(await view.ApplyAsync(renamed, null) == 2);

var rebuilt = LoadSearch.Bind(sql, facilities, "fresh", pageSize: 3, operatorDataSource: operators);
Check(await rebuilt.BackfillAsync() == 4);
foreach (var id in new[] { "a", "b", "c", "d", "e" })
    Check(System.Text.Json.JsonSerializer.Serialize(await view.GetAsync(id)) ==
          System.Text.Json.JsonSerializer.Serialize(await rebuilt.GetAsync(id)));
// An offline root deletion is reconciled by the next full scan, even without a change image.
await new NpgsqlCommand("delete from loads where id='d'", sql).ExecuteNonQueryAsync();
Check(await view.BackfillAsync() == 3);
Check(await view.GetAsync("d") is null && await view.ApplyAsync(added, null) == 0);
Console.WriteLine("Passed rollback, resume, shared rename, missing insert, unrelated change, move, deletes and rebuild parity.");

static void Check(bool condition)
{
    if (!condition)
        throw new InvalidOperationException("Load search invariant failed.");
}
