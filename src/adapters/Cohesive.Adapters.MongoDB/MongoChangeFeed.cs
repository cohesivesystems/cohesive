using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Security.Cryptography;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Prelude;
using Cohesive.Relations.Acquisition;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Realization;
using Cohesive.Relations.Serialization;
using Cohesive.Storage.Materialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Cohesive.Adapters.MongoDB;

/// <summary>Positioned change stream for a single collection of flat string documents.
/// Each call borrows the client and closes its own cursor. The rooted view supplies the baseline.</summary>
/// <typeparam name="T">Document with a string Id mapped to _id and matching CLR and semantic member names.</typeparam>
public sealed class MongoChangeFeed<T> : IRootedChangeFeed where T : class
{
    const string Profile = "mongo/change-stream/v1";
    const int Version = 1;
    const int MaximumItems = 128;
    const int MaximumBytes = 16 * 1024 * 1024;
    static readonly System.Text.Json.JsonSerializerOptions Json = MaterializationJsonSerializer.CreateOptions();
    readonly IMongoCollection<BsonDocument> collection;
    readonly MaterializationAuthenticatedValueCodec tokens;
    readonly ImmutableArray<RelationQuerySourceReadField> fields;
    readonly string incarnation;

    /// <inheritdoc />
    public MaterializationSourceScope Scope { get; }

    /// <inheritdoc />
    public MaterializationSourceDescriptor Descriptor { get; }

    /// <summary>Bind a collection with required change stream pre/post images and listCollections permission.</summary>
    /// <param name="collection">Borrowed collection on a replica set with string document keys.</param>
    /// <param name="identity">The string property stored as _id.</param>
    /// <param name="positionKey">Persistent authentication key of at least 32 bytes, copied on bind.</param>
    /// <param name="ct">Cancels collection inspection.</param>
    /// <returns>A feed pinned to this collection UUID and mapping.</returns>
    /// <exception cref="ArgumentException">Invalid mapping or key.</exception>
    /// <exception cref="InvalidOperationException">The collection or required images are unavailable.</exception>
    /// <exception cref="MongoException">Collection inspection failed.</exception>
    /// <exception cref="OperationCanceledException">Inspection was cancelled.</exception>
    public static async Task<MongoChangeFeed<T>> OpenAsync(IMongoCollection<T> collection,
        Expression<Func<T, string>> identity, ReadOnlyMemory<byte> positionKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var raw = collection.Database.GetCollection<BsonDocument>(collection.CollectionNamespace.CollectionName);
        return new(raw, identity, positionKey, await InspectAsync(raw, ct));
    }

    static async Task<string> InspectAsync(IMongoCollection<BsonDocument> raw, CancellationToken ct)
    {
        using var cursor = await raw.Database.ListCollectionsAsync(new()
        {
            Filter = new BsonDocument("name", raw.CollectionNamespace.CollectionName)
        }, ct);
        var info = (await cursor.ToListAsync(ct)).SingleOrDefault();
        if (info?["options"].AsBsonDocument.GetValue("changeStreamPreAndPostImages", BsonNull.Value)
            is not BsonDocument images || images.GetValue("enabled", false) != true)
            throw new InvalidOperationException("A collection with change stream pre/post images is required.");
        return Convert.ToHexStringLower(info["info"]["uuid"].AsBsonBinaryData.Bytes);
    }

    MongoChangeFeed(IMongoCollection<BsonDocument> raw, Expression<Func<T, string>> identity,
        ReadOnlyMemory<byte> key, string incarnation)
    {
        collection = raw;
        this.incarnation = incarnation;
        var authority = $"{Profile}/{raw.CollectionNamespace.FullName}/{incarnation}";
        var author = RelationQuery.Expression();
        var shape = author.Clr.Shape<T>();
        var input = author.Source(shape);
        var query = author.BuildQuery(new(authority), new("documents"), author.Rows(input, id: "rows"));
        var compilation = RelationQueryStaticCompiler.Compile(new(query.CreateDocument(), author.ShapeDocuments));
        var plan = compilation.Plan ?? throw new InvalidOperationException(string.Join(Environment.NewLine, compilation.Diagnostics));
        var placement = RelationQueryPlacement.For(plan);
        var source = placement.Source(authority, new RelationQueryTargetCapabilityProfile(new("mongodb"), new(Profile),
            [RelationQueryDocument.CurrentSchemaVersion], [RelationQueryCompilationProvenance.CurrentCompilerProfile]));
        placement.PlaceSource(source, shape).Identity(identity, "_id").FieldsBySemanticPath();
        var placed = placement.Build().RequireValue().Placement;
        var binding = placed.Bindings.Single();
        var map = BsonClassMap.LookupClassMap(typeof(T));
        if (map.IdMemberMap is null || binding.Identity?.SemanticPath != FieldPath.FromField(map.IdMemberMap.MemberName)
            || map.AllMemberMaps.Any(m => m.MemberType != typeof(string)))
            throw new ArgumentException("Use a flat string document with identity bound to its BSON _id.", nameof(identity));
        fields = [.. map.AllMemberMaps.Select(m => new RelationQuerySourceReadField(binding.Input,
            FieldPath.FromField(m.MemberName), m.ElementName, RelationQuerySourceReadFieldPurpose.SemanticInput))];
        var domain = StrictDocumentJson.GetCanonicalBytes(new { Profile, placed.Fingerprint, Fields = fields }, Json);
        Scope = new(new("sha256", Profile, Convert.ToHexStringLower(SHA256.HashData(domain))), binding,
            new(authority), new(Profile));
        tokens = new(Profile + "/", domain, key.Span, maximumValueCharacters: 65536);
        Descriptor = new(source.Id, placed.SourceInstances.Single().ExecutionDomain,
            new(new(Profile), MaterializationEndpointRole.Source, source.Id.Value,
            [new(new(Profile), MaterializationCapabilityKind.SourceChangeDelivery, CapabilityRealizationKind.Constrained,
                [MaterializationGuaranteeKind.BaselinePlusCatchUp, MaterializationGuaranteeKind.AtLeastOnceDelivery,
                 MaterializationGuaranteeKind.CompleteMutationDelivery, MaterializationGuaranteeKind.BeforeImage],
                [new(MaterializationLimitKind.ChangeItems, MaximumItems), new(MaterializationLimitKind.ReadBytes, MaximumBytes)],
                [authority], "Requires retained change history and exact pre/post images.")]));
    }

    MaterializationSourcePosition Position(BsonDocument token) => new(Version, Scope, tokens.Encode(token.ToBson()));

    async Task<IChangeStreamCursor<ChangeStreamDocument<BsonDocument>>> WatchAsync(
        MaterializationSourceScope scope, BsonDocument? resume, int count, CancellationToken ct)
    {
        if (scope != Scope) throw new ArgumentException("Wrong collection scope.", nameof(scope));
        var cursor = await collection.WatchAsync(new ChangeStreamOptions
        {
            ResumeAfter = resume, BatchSize = count, MaxAwaitTime = TimeSpan.FromSeconds(1),
            FullDocument = ChangeStreamFullDocumentOption.Required,
            FullDocumentBeforeChange = ChangeStreamFullDocumentBeforeChangeOption.Required
        }, ct);
        try
        {
            // Verify after opening so a replacement between bind and watch cannot provide a new cut.
            if (await InspectAsync(collection, ct) != incarnation || !await cursor.MoveNextAsync(ct))
                throw new InvalidOperationException("Collection replaced or stream ended. Rebuild the partition.");
            return cursor;
        }
        catch
        {
            cursor.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<MaterializationSourcePosition> CaptureCurrentPositionAsync(
        OperationContext context, MaterializationSourceScope scope)
    {
        using var cursor = await WatchAsync(scope, null, 1, context.CancellationToken);
        return Position(cursor.GetResumeToken() ?? throw new InvalidOperationException("No resumable collection cut."));
    }

    /// <inheritdoc />
    public async ValueTask<MaterializationChangePage> ReadChangesAsync(OperationContext context,
        MaterializationChangeReadRequest request)
    {
        if (request.AfterPosition.FormatVersion != Version)
            throw new ArgumentException("Unknown MongoDB position version.", nameof(request));
        var resume = BsonSerializer.Deserialize<BsonDocument>(
            tokens.Decode(request.AfterPosition.Value, nameof(request), "MongoDB resume token"));
        var count = Math.Min(MaximumItems, request.MaximumDeliveries);
        using var cursor = await WatchAsync(request.Scope, resume, count, context.CancellationToken);
        var page = ImmutableArray.CreateBuilder<MaterializationChangeDelivery>();
        var remaining = Math.Min(MaximumBytes, request.MaximumBytes);
        foreach (var item in cursor.Current)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (page.Count == count) break;
            var change = Delivery(item, context.UtcNow);
            remaining -= StrictDocumentJson.GetCanonicalBytes(change, Json).LongLength;
            if (remaining < 0)
            {
                if (page.Count == 0) throw new InvalidOperationException("One MongoDB delivery exceeds the page byte limit.");
                break;
            }
            page.Add(change);
        }
        // A batch watermark can cover events excluded by the byte limit. Only use it for empty batches.
        if (page.Count == 0)
            return new([], cursor.GetResumeToken() is { } token ? Position(token) : request.AfterPosition,
                MaterializationChangePageState.CaughtUp);
        return new(page.ToImmutable(), page[^1].Change.Position!, MaterializationChangePageState.MoreAvailable);
    }

    MaterializationChangeDelivery Delivery(ChangeStreamDocument<BsonDocument> item, DateTimeOffset observed)
    {
        var kind = item.OperationType switch
        {
            ChangeStreamOperationType.Insert when item.FullDocument != null => MaterializationChangeKind.Create,
            ChangeStreamOperationType.Update or ChangeStreamOperationType.Replace
                when item.FullDocumentBeforeChange != null && item.FullDocument != null => MaterializationChangeKind.Update,
            ChangeStreamOperationType.Delete when item.FullDocumentBeforeChange != null => MaterializationChangeKind.Delete,
            _ => throw new InvalidOperationException($"Unsupported or incomplete change {item.OperationType}. Rebuild required.")
        };
        var id = item.DocumentKey["_id"].AsString;
        var position = Position(item.ResumeToken);
        var eventId = Convert.ToHexStringLower(SHA256.HashData(item.ResumeToken.ToBson()));
        var occurred = DateTimeOffset.FromUnixTimeSeconds(item.ClusterTime.Timestamp);
        if (observed < occurred) observed = occurred;
        return new(new(eventId), new(new(eventId), id, Scope, Scope.Shape, position, kind,
            Image(item.FullDocumentBeforeChange), Image(item.FullDocument), occurred, observed), observed);
    }

    RelationQuerySourceReadObservation? Image(BsonDocument? document)
    {
        if (document is null) return null;
        var values = ImmutableArray.CreateBuilder<RelationQuerySourceReadFieldResult>(fields.Length);
        foreach (var field in fields)
        {
            if (!document.TryGetValue(field.SourceSelector, out var value))
                values.Add(new(field, RelationQuerySourceReadFieldState.Missing));
            else if (value.IsBsonNull)
                values.Add(new(field, RelationQuerySourceReadFieldState.Null));
            else
                values.Add(new(field, RelationQuerySourceReadFieldState.Value, ObservationValue.FromString(value.AsString)));
        }
        return new(document["_id"].AsString, Scope.Shape, values.MoveToImmutable());
    }
}
