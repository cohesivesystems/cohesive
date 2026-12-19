using System.Linq.Expressions;
using MongoDB.Driver;

namespace Cohesive.Adapters.MongoDB;

/// <summary>MongoDB providers for bounded relation inputs.</summary>
public static class MongoLookups
{
    /// <summary>Bind a collection to the inferred target or owner property.
    /// The MongoDB serializer resolves its BSON name, including the document ID.</summary>
    public static Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> Lookup<T>(
        this IMongoDatabase database, string collection, Expression<Func<T, string>> key) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        return Reader<T>(database, collection, ids => Builders<T>.Filter.In(key, ids));
    }

    /// <summary>Look up documents by string _id. The caller supplies the full take including
    /// the overflow row, so an incomplete lookup can be rejected by the page reader.</summary>
    public static Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> ById<T>(
        this IMongoDatabase database, string collection) where T : class
        => Reader<T>(database, collection, ids => Builders<T>.Filter.In("_id", ids));

    static Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> Reader<T>(
        IMongoDatabase database, string collection, Func<IReadOnlyList<string>, FilterDefinition<T>> filter)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        var rows = database.GetCollection<T>(collection);
        return async (ids, take, ct) =>
        {
            ArgumentNullException.ThrowIfNull(ids);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
            ct.ThrowIfCancellationRequested();
            if (ids.Count == 0) return [];
            return (await rows.Find(filter(ids)).Limit(take).ToListAsync(ct).ConfigureAwait(false)).ToArray();
        };
    }
}
