using System.Text.Json;
using Cohesive.Authoring;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Relations.Authoring;
using Cohesive.Storage;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    PostgresEntityEvents StreamFor<TEntity, TFact>(EntityEventRelation<TEntity, TFact> source) where TEntity : notnull where TFact : notnull
    {
        _ = bindings.Mapping(source.Entity);
        var events = streams?.GetValueOrDefault(source.Entity.Definition.StateShape.QualifiedId);
        if (events is null || !events.Supports(source.Definition))
            throw new InvalidOperationException("The bound runtime does not record this exact event.");
        return events;
    }

    /// <summary>Read one business event relation in subject and position order. Never truncate an incomplete result.</summary>
    public Task<IReadOnlyList<RecordedEvent<TFact>>> ReadEventsAsync<TEntity, TFact>(
        EntityEventRelation<TEntity, TFact> events, string partition, int maximumRows = 1000,
        CancellationToken cancellationToken = default) where TEntity : notnull where TFact : notnull =>
        StreamFor(events).ReadFacts<TFact>(runtime.DataSource, events.Definition, partition, maximumRows, cancellationToken);

    /// <summary>Run a canonical relation query over the complete bounded partition of typed facts.
    /// The source is read from PostgreSQL and the query is evaluated locally. The bound applies before filtering.</summary>
    public async Task<TResult> QueryEventsAsync<TEntity, TFact, TResult>(EntityEventRelation<TEntity, TFact> events,
        string partition, RelationQuery<Unit, TResult> query, int maximumRows = 1000,
        CancellationToken cancellationToken = default) where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(query);
        var facts = await ReadEventsAsync(events, partition, maximumRows, cancellationToken).ConfigureAwait(false);
        return query.EvaluateInMemory(default, rows => rows.BindRows(
            new ClrAuthoringContext().Shape<RecordedEvent<TFact>>(), facts, e => new { e.Subject, e.Position }),
            maximumRows, cancellationToken);
    }
}

internal sealed partial class PostgresEntityEvents
{
    internal bool Supports(EventSourceDefinition source) => policy.Reducers.Contains(source.Evolution);
    internal string Stream => stream;
    internal string EntityType => projection.EntityType;
    internal string Schema => mapping.Table.SchemaName!.Value.Value;

    static EntityStreamEntry Decode(byte[] bytes, string digest, string entityType, string partition, string id, long position)
    {
        if (EntityStorageJson.Hash(bytes) != digest)
            throw new EntityStreamIntegrityException("Invalid entity event digest.");
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes, EntityStorageJson.Options);
            if (envelope is { Format: 1, Action: { } entry } && envelope.Entity == entityType &&
                envelope.Partition == partition && envelope.Id == id && entry.Position == position) return entry;
        }
        catch (JsonException) { throw new EntityStreamIntegrityException("Invalid retained event encoding."); }
        throw new EntityStreamIntegrityException("Event contradicts stream identity.");
    }

    internal async Task<IReadOnlyList<RecordedEvent<TFact>>> ReadFacts<TFact>(NpgsqlDataSource db,
        EventSourceDefinition source, string partition, int maximumRows, CancellationToken ct) where TFact : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        await using var read = db.CreateCommand($"""
            SELECT subject, position, occurred_at, body, digest FROM {stream}
            WHERE scope=$1 AND (convert_from(body,'UTF8')::jsonb -> 'action' -> 'reducer') = $2::jsonb
            ORDER BY subject,position LIMIT $3
            """);
        read.Parameters.AddWithValue(partition);
        read.Parameters.AddWithValue(JsonSerializer.Serialize(source.Evolution, EntityStorageJson.Options));
        read.Parameters.AddWithValue(1L + maximumRows);
        var materialize = ObservationMaterializer.PrepareJsonValue<TFact>();
        List<RecordedEvent<TFact>> facts = [];
        await using var rows = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var budget = MaxBytes;
        while (await rows.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = rows.GetString(0);
            var position = rows.GetInt64(1);
            var bytes = rows.GetFieldValue<byte[]>(3);
            if (facts.Count == maximumRows || (budget -= bytes.Length) < 0)
                throw new InvalidOperationException("Event relation read budget exceeded.");
            var entry = Decode(bytes, rows.GetString(4), EntityType, partition, id, position);
            if (entry.Reducer != source.Evolution || entry.Fact?.Contract != source.Payload ||
                entry.Fact.Value is not { } value || materialize(value) is not { } payload)
                throw new EntityStreamIntegrityException("Invalid business event.");
            facts.Add(new(partition, id, position, rows.IsDBNull(2) ? null : rows.GetFieldValue<DateTimeOffset>(2), payload));
        }
        return facts;
    }
}
