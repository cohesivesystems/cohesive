using Cohesive.Relations.Authoring;

// Each child branch has its own identity. Two tracks and three reviews
// should produce two lists of those lengths, even when a lookup is missing.
var albums = RelationQuery.Expression().Rooted<Album>(a => a.Id);
var tracks = albums.Children<Track>(t => t.AlbumId);
var reviews = albums.Children<Review>(r => r.AlbumId);
var artists = albums.Optional<Track, Artist>(tracks, t => t.ArtistId);
var plan = albums.Project<Card>().Identity(c => c.Id)
    .Collection(c => c.Songs, tracks, t => t.Id, s => s.Id, song =>
    {
        song.Field(s => s.Number, tracks, t => t.Number).OrderBy(s => s.Number);
        song.Field(s => s.Artist, artists, a => a.Name);
    })
    .Collection(c => c.Ratings, reviews, r => r.Id, r => r.Id,
        rating => rating.Field(r => r.Stars, reviews, r => r.Stars))
    .BuildRelation(new("Catalog"));

const int limit = 3;
Track[] songs = [new("a", "x", 2, "unknown"), new("b", "x", 1, "p")];
Review[] scores = [new("r3", "x", 3), new("r2", "x", 5), new("r1", "x", 4)];
Artist[] people = [new("p", "Ada")];
var sources = new RootedPageSources()
    .Bind<Track>((ids, _) => Read(songs, t => t.AlbumId, ids))
    .Bind<Review>((ids, _) => Read(scores, r => r.AlbumId, ids))
    .Bind<Artist>((ids, _) => Read(people, a => a.Id, ids));
var page = await plan.ReadPageAsync(new Album[] { new("x"), new("y") }, sources,
    new(Roots: 2, SourceRows: limit, Dependencies: 20));
var card = page.Rows.Single(c => c.Id == "x");
var empty = page.Rows.Single(c => c.Id == "y");
if (!card.Songs.SequenceEqual([new Song("b", 1, "Ada"), new Song("a", 2, null)]) ||
    !card.Ratings.SequenceEqual([new Rating("r1", 4), new Rating("r2", 5), new Rating("r3", 3)]) ||
    empty.Songs.Count != 0 || empty.Ratings.Count != 0)
    throw new InvalidOperationException("Unexpected projection.");
Console.WriteLine("Verified two independent collections, a missing artist and an empty album.");

// Fetch one extra row so the SDK can reject overflow. Push this limit to
// the provider. The PostgreSQL adapter's Bind callback supplies take directly.
static Task<T[]> Read<T>(T[] rows, Func<T, string> key, IReadOnlyList<string> ids) =>
    Task.FromResult(rows.Where(row => ids.Contains(key(row))).Take(limit + 1).ToArray());

record Album(string Id);
record Track(string Id, string AlbumId, int Number, string ArtistId);
record Review(string Id, string AlbumId, int Stars);
record Artist(string Id, string Name);
record Song(string Id, int Number, string? Artist);
record Rating(string Id, int Stars);
record Card(string Id, IReadOnlyList<Song> Songs, IReadOnlyList<Rating> Ratings);
