// PostgresRootedView quickstart — one persisted document per playlist.
// Install Cohesive.Adapters.Postgres. Use an open Npgsql connection and
// an unpooled operator data source (Pooling=false;Enlist=false) on the same database and role.
//
// Tables: playlists(id text collate "C" primary key, title text, creator_id text)
//         tracks(id text primary key, playlist_id text, position int)
// Index tracks(playlist_id). Flat record properties map to snake_case columns.
// The creator directory can live outside PostgreSQL.

using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Examples.Playlists;

public sealed record Playlist(string Id, string Title, string CreatorId);
public sealed record Track(string Id, string PlaylistId, int Position);
public sealed record Creator(string Id, string Name);
public sealed record TrackCard(string Id, int Position);
public sealed record PlaylistCard(string Id, string Title, string? CreatorName, IReadOnlyList<TrackCard> Tracks);

public static class PlaylistIndex
{
    // Compile once. Children matches the owner's ID. Optional keeps a missing match as null.
    // For a reference on a child, use root.Optional<Track, Artist>(tracks, t => t.ArtistId)
    // and project the resulting binding inside the collection callback.
    static RootedRelation<PlaylistCard> Describe()
    {
        var root = RelationQuery.Expression().Rooted<Playlist>(p => p.Id);
        var tracks = root.Children<Track>(t => t.PlaylistId);
        var creators = root.Optional<Creator>(p => p.CreatorId);

        return root.Project<PlaylistCard>()
            .Identity(card => card.Id)
            .Field(card => card.Title, root.Root, p => p.Title)
            .Field(card => card.CreatorName, creators, c => c.Name)
            .Collection(card => card.Tracks, tracks, t => t.Id, item => item.Id, child =>
            {
                child.Field(item => item.Position, tracks, t => t.Position);
                child.OrderBy(item => item.Position); // Ties use ordinal child ID.
            })
            .BuildRelation(new("PlaylistCards"));
    }

    static readonly RootedRelation<PlaylistCard> Plan = Describe();

    // Fetch only the requested IDs in one batch. Apply take at the provider:
    // it includes one extra row so the SDK can reject overflow before committing.
    // If creators live in SQL instead, replace Bind with .Table<Creator>("creators", c => c.Id).
    public static PostgresRootedView<Playlist, PlaylistCard> Open(
        NpgsqlConnection sql, NpgsqlDataSource operators,
        Func<IReadOnlyList<string>, int, CancellationToken, Task<Creator[]>> readCreators,
        string schema = "public")
        => PostgresRootedView.For<Playlist>(sql, "playlists", p => p.Id,
                new(Roots: 20, SourceRows: 500, Dependencies: 1000), schema)
            .Table<Track>("tracks", t => t.PlaylistId)
            .Bind<Creator>(readCreators)
            .Open("playlist-index", Plan, card => card.Id, operators);
}

// var view = PlaylistIndex.Open(sql, operators, readCreators);
// await view.InitializeAsync();              // Install durable storage.
// await view.BackfillAsync();                // Page by playlist, resume and publish.
// var card = await view.GetAsync("mix");     // Stored document, null for a missing ID.
// await view.ApplyAsync(before, after);      // Deliver a committed change, null for an absent side.
// Get and Apply require a published view. Backfill again after changing the plan.
// Each page has separate limits for roots, rows per source and dependency pairs.
