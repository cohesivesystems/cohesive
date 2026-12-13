using System.Text.Json;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using MongoDB.Driver;
using Npgsql;

// The example owns its connection-local SQL tables and a fresh Mongo collection.
await using var sql = new NpgsqlConnection($"Host=127.0.0.1;Port={args[0].Split(':').Last()};Username=postgres;Password=local-example");
await sql.OpenAsync();
using var mongo = new MongoClient($"mongodb://{args[1]}");
var facilities = mongo.GetDatabase("example").GetCollection<Facility>($"facilities_{Guid.NewGuid():N}");
await new NpgsqlCommand("""
    create temp table loads(id text collate "C" primary key);
    create temp table stops(id text primary key, load_id text, facility_id text);
    create index on stops(load_id);
    create temp table documents(id text collate "C" primary key, body jsonb);
    create temp table dependencies(source text, key text, root text collate "C" references documents on delete cascade,
                                   primary key(source,key,root));
    create index on dependencies(root);
    insert into loads values ('a'),('b'),('c'),('d'),('e');
    insert into stops values ('1','a','f'),('2','b','f'),('3','c','f'),('4','d','missing');
    """, sql).ExecuteNonQueryAsync();
await facilities.InsertOneAsync(new("f", "Dock"));

var relation = Routes();
const int limit = 100;
var sources = new RootedPageSources()
    .Bind<Stop>(async (ids, ct) =>
    {
        await using var command = new NpgsqlCommand(
            "select id, load_id, facility_id from stops where load_id = any($1) limit $2", sql);
        command.Parameters.AddWithValue(ids.ToArray());
        command.Parameters.AddWithValue(limit + 1);
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<Stop> stops = [];
        while (await reader.ReadAsync(ct))
            stops.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return stops.ToArray();
    })
    .Bind<Facility>(async (ids, ct) =>
    {
        var rows = await facilities.Find(f => ids.Contains(f.Id)).Limit(limit + 1).ToListAsync(ct);
        return rows.ToArray();
    });

// The same reader handles backfill and paged invalidation. Advance only after commit.
async Task<int> Refresh(string? facility = null, int size = 2)
{
    var cursor = "";
    var count = 0;
    while (true)
    {
        await using var command = new NpgsqlCommand(facility is null
            ? "select id from loads where id > $1 order by id limit $2"
            : "select root from dependencies where source = 'Facility' and key = $3 and root > $1 order by root limit $2", sql);
        command.Parameters.AddWithValue(cursor);
        command.Parameters.AddWithValue(size);
        if (facility is not null)
            command.Parameters.AddWithValue(facility);
        List<Load> roots = [];
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                roots.Add(new(reader.GetString(0)));
        if (roots.Count == 0)
            return count;
        await Write(roots);
        count += roots.Count;
        cursor = roots[^1].Id;
    }
}

async Task Write(IReadOnlyList<Load> roots)
{
    var page = await relation.ReadPageAsync(roots, sources, limit);
    await using var transaction = await sql.BeginTransactionAsync();
    await using var replace = new NpgsqlCommand("""
        delete from documents where id = any($1)
        """, sql, transaction);
    replace.Parameters.AddWithValue(roots.Select(r => r.Id).ToArray());
    await replace.ExecuteNonQueryAsync();
    await using var insert = new NpgsqlCommand("""
        with written as (
            insert into documents select doc->>'Id', doc from jsonb_array_elements($1::jsonb) doc returning id
        )
        insert into dependencies
        select source, key, root from jsonb_to_recordset($2::jsonb) as d(source text, key text, root text)
        join written on root = id
        """, sql, transaction);
    insert.Parameters.AddWithValue(JsonSerializer.Serialize(page.Rows));
    insert.Parameters.AddWithValue(JsonSerializer.Serialize(page.Dependencies.Select(d =>
        new { source = d.Source.Name, key = d.Key, root = d.Root })));
    await insert.ExecuteNonQueryAsync();
    await transaction.CommitAsync();
}

async Task<string> Snapshot()
{
    await using var command = new NpgsqlCommand("select jsonb_agg(body order by id)::text from documents", sql);
    return (string)(await command.ExecuteScalarAsync())!;
}

static void Check(bool condition)
{
    if (!condition)
        throw new InvalidOperationException("Load search invariant failed.");
}

Check(await Refresh() == 5);
await facilities.ReplaceOneAsync(f => f.Id == "f", new Facility("f", "Renamed"));
Check(await Refresh("f") == 3);
var renamed = JsonSerializer.Deserialize<Route[]>(await Snapshot())!;
Check(renamed.Take(3).All(r => r.Stops.Single().Name == "Renamed"));
await facilities.InsertOneAsync(new("missing", "New"));
Check(await Refresh("missing") == 1);
Check(await Refresh("irrelevant") == 0);
await new NpgsqlCommand("update stops set load_id = 'e' where id = '1'", sql).ExecuteNonQueryAsync();
// Both owner IDs come from the change's before and after images.
await Write([new("a"), new("e")]);
var moved = await Snapshot();
var rows = JsonSerializer.Deserialize<Route[]>(moved)!;
Check(rows[0].Stops.Count == 0 && rows[3].Stops.Single().Name == "New");
Check(rows[4].Stops.Single() == new Item("1", "Renamed"));
await facilities.DeleteOneAsync(f => f.Id == "f");
Check(await Refresh("f", 1) == 3);
Check(await Refresh("missing", 1) == 1);
var incremental = await Snapshot();
Check(JsonSerializer.Deserialize<Route[]>(incremental)![4].Stops.Single().Name is null);
await new NpgsqlCommand("truncate documents, dependencies", sql).ExecuteNonQueryAsync();
Check(await Refresh(size: 3) == 5 && await Snapshot() == incremental);
Console.WriteLine("Passed shared rename, missing insert, unrelated change, move, delete and rebuild parity.");

static RootedRelation<Route> Routes()
{
    var author = RelationQuery.Expression();
    var loads = author.Source<Load>();
    var stops = author.TraverseInverse(loads.Node, loads.Binding,
        author.Relationship<Stop, Load>(s => s.LoadId, id: new("Stop.Load")),
        joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
    var facilities = author.Traverse(stops, stops.Binding,
        author.Relationship<Stop, Facility>(s => s.FacilityId, id: new("Stop.Facility")),
        joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
    return author.SingleOrDefault<Route>().From(facilities, loads, l => l.Id)
        .Identity(r => r.Id)
        .Collection(r => r.Stops, stops, s => s.Id, i => i.Id,
            child => child.Field(i => i.Name, facilities, f => f.Name))
        .BuildRelation(new("Route"));
}

public sealed record Load(string Id);
public sealed record Stop(string Id, string LoadId, string FacilityId);
public sealed record Facility(string Id, string Name);
public sealed record Item(string Id, string? Name);
public sealed record Route(string Id, IReadOnlyList<Item> Stops);
