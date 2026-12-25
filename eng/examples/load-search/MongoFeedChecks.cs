using Cohesive.Adapters.MongoDB;
using Cohesive.Prelude;
using Cohesive.Storage.Materialization;
using MongoDB.Driver;

internal static class MongoFeedChecks
{
    // Runs last against the disposable collection, after all subscribers have stopped.
    internal static async Task RunAsync(IMongoCollection<Facility> facilities, MongoChangeFeed<Facility> feed,
        byte[] key, CancellationToken ct)
    {
        var context = OperationContext.Create(cancellationToken: ct);
        var start = await feed.CaptureCurrentPositionAsync(context, feed.Scope);
        await facilities.InsertManyAsync([new("small", "A"), new("large", new string('x', 100_000))],
            cancellationToken: ct);
        ValueTask<MaterializationChangePage> Read(MaterializationSourcePosition after, long bytes) =>
            feed.ReadChangesAsync(context, new(feed.Scope, after, maximumDeliveries: 8, maximumBytes: bytes));

        var first = await Read(start, 32_768);
        if (first.Deliveries.Single().Change.SubjectIdentity != "small" ||
            first.ThroughPosition != first.Deliveries.Single().Change.Position)
            throw new InvalidOperationException("A partial page must stop at the last admitted event.");
        try
        {
            await Read(first.ThroughPosition, 32_768);
            throw new Exception("An oversized first delivery was skipped.");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("byte limit", StringComparison.Ordinal)) { }
        var second = await Read(first.ThroughPosition, 1_000_000);
        if (second.Deliveries.Single().Change.SubjectIdentity != "large")
            throw new InvalidOperationException("A byte-limited batch lost the next event.");
        await facilities.DeleteOneAsync(f => f.Id == "large", ct);
        var deleted = (await Read(second.ThroughPosition, 1_000_000)).Deliveries.Single().Change;
        if (deleted.Kind != MaterializationChangeKind.Delete || deleted.Before?.Identity != "large" || deleted.After != null)
            throw new InvalidOperationException("Expected the deleted document's previous image.");

        var name = facilities.CollectionNamespace.CollectionName;
        await facilities.Database.DropCollectionAsync(name, ct);
        await facilities.Database.CreateCollectionAsync(name,
            new CreateCollectionOptions { ChangeStreamPreAndPostImagesOptions = new() { Enabled = true } },
            cancellationToken: ct);
        var replacement = await MongoChangeFeed<Facility>.OpenAsync(facilities, f => f.Id, key, ct);
        if (replacement.Scope == feed.Scope)
            throw new InvalidOperationException("Recreated collection retained its prior identity.");
        try
        {
            await feed.CaptureCurrentPositionAsync(context, feed.Scope);
            throw new Exception("An obsolete binding established a new cut.");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("replaced", StringComparison.Ordinal)) { }
    }
}
