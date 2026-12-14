using MongoDB.Driver;

namespace Cohesive.Adapters.MongoDB;

/// <summary>Bounded document readers for rooted page providers.</summary>
public static class MongoLookup
{
    /// <summary>Read a named collection by string _id using the database's collection defaults.</summary>
    /// <typeparam name="T">Document type with a string BSON identity.</typeparam>
    /// <param name="database">Database serving the documents.</param>
    /// <param name="collection">Physical collection name.</param>
    /// <returns>A reader that honors the supplied limit including the overflow row.</returns>
    public static Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> ById<T>(
        this IMongoDatabase database, string collection)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.GetCollection<T>(collection).ById();
    }

    /// <summary>Read documents by string _id, retaining the configured collection and serializer.</summary>
    /// <typeparam name="T">Document type with a string BSON identity.</typeparam>
    /// <param name="collection">Collection serving the documents.</param>
    /// <returns>A reader accepting keys, a positive limit including the overflow row, and cancellation.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The reader received a nonpositive limit.</exception>
    public static Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> ById<T>(
        this IMongoCollection<T> collection)
    {
        ArgumentNullException.ThrowIfNull(collection);
        return async (ids, take, ct) =>
        {
            // MongoDB treats a limit of zero as unbounded.
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
            ct.ThrowIfCancellationRequested();
            if (ids.Count == 0) return [];
            var filter = Builders<T>.Filter.In("_id", ids);
            return (await collection.Find(filter).Limit(take).ToListAsync(ct).ConfigureAwait(false)).ToArray();
        };
    }
}
