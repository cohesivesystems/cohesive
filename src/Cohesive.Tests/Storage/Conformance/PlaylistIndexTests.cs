using Examples.Playlists;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    [PostgresFact]
    public async Task PlaylistQuickstartPublishesTracksAndRefreshesMissingCreator()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
            { Pooling = false, Enlist = false };
        await using var operators = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var sql = await operators.OpenConnectionAsync();
        var schema = "playlist_" + Guid.NewGuid().ToString("N");
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.playlists(id text collate "C" primary key, title text, creator_id text);
                create table {schema}.tracks(id text primary key, playlist_id text, position int);
                create index on {schema}.tracks(playlist_id);
                insert into {schema}.playlists values ('mix','Morning','a'),('empty','Evening','b');
                insert into {schema}.tracks values ('z','mix',2),('y','mix',1),('x','mix',1);
                """);
            var creators = new List<Creator> { new("b", "Sam") };
            var view = PlaylistIndex.Open(sql, operators, (ids, take, _) =>
                Task.FromResult(creators.Where(c => ids.Contains(c.Id)).Take(take).ToArray()), schema);
            await view.InitializeAsync();
            await view.BackfillAsync();
            var mix = await view.GetAsync("mix");
            Assert.Equal("Morning", mix!.Title);
            Assert.Null(mix.CreatorName);
            Assert.Equal(["x", "y", "z"], mix.Tracks.Select(t => t.Id));
            Assert.Empty((await view.GetAsync("empty"))!.Tracks);
            creators.Add(new("a", "Alex"));
            await view.ApplyAsync(null, creators[^1]);
            Assert.Equal("Alex", (await view.GetAsync("mix"))!.CreatorName);
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
