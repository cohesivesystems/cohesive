using MongoDB.Driver;

namespace Cohesive.Adapters.MongoDB;

/// <summary>MongoDB providers for bounded relation inputs.</summary>
public static class MongoLookups
{
    /// <summary>Look up documents by string _id. The caller supplies the full take including
    /// the overflow row, so an incomplete lookup can be rejected by the page reader.</summary>
    public static Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> ById<T>(
        this IMongoDatabase database, string collection) where T : class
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
            var filter = Builders<T>.Filter.In("_id", ids);
            return (await rows.Find(filter).Limit(take).ToListAsync(ct).ConfigureAwait(false)).ToArray();
        };
    }
}
