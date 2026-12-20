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
    /// <summary>Prepare typed historical reads for this exact attributed event runtime.</summary>
    /// <remarks>The caller authorizes both the audit and the selected event payload before reading.</remarks>
    public EntityHistory<TEntity> History<TEntity>(EntityRuntime<TEntity> entity) where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        var audit = Audit(entity.Entity);
        var stream = streams?.GetValueOrDefault(entity.Definition.StateShape.QualifiedId);
        if (stream is null || !stream.Owns(entity.Events))
            throw new InvalidOperationException("Expected the registered event runtime.");
        return new BoundHistory<TEntity>(entity, audit, stream, runtime.DataSource);
    }

    sealed class BoundHistory<TEntity>(EntityRuntime<TEntity> entity, IEntityAuditReader audit,
        PostgresEntityEvents stream, NpgsqlDataSource db) : EntityHistory<TEntity>(entity, audit) where TEntity : notnull
    {
        protected override async Task<RecordedEvent<TFact>?> LookupAsync<TFact>(EntityEventRelation<TEntity, TFact> source,
            string partition, string id, Guid changeId, CancellationToken cancellationToken)
        {
            var facts = await stream.ReadFacts(db, source, partition, 1, cancellationToken,
                (id, changeId)).ConfigureAwait(false);
            return facts.SingleOrDefault();
        }
    }

    PostgresEntityEvents StreamFor<TEntity, TFact>(EntityEventRelation<TEntity, TFact> source) where TEntity : notnull where TFact : notnull
    {
        _ = bindings.Mapping(source.Entity);
        var events = streams?.GetValueOrDefault(source.Entity.Definition.StateShape.QualifiedId);
        if (events is null || source.Revisions.Any(r => !events.Supports(r.Source)))
            throw new InvalidOperationException("The bound runtime does not record this exact event.");
        return events;
    }

    /// <summary>Read one business event relation in subject and position order. Never truncate an incomplete result.</summary>
    public Task<IReadOnlyList<RecordedEvent<TFact>>> ReadEventsAsync<TEntity, TFact>(
        EntityEventRelation<TEntity, TFact> events, string partition, int maximumRows = 1000,
        CancellationToken cancellationToken = default) where TEntity : notnull where TFact : notnull =>
        StreamFor(events).ReadFacts(runtime.DataSource, events, partition, maximumRows, cancellationToken);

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
    internal bool Owns(EntityEventPolicy? candidate) => ReferenceEquals(policy, candidate);
    internal bool Supports(EventSourceDefinition source) => policy.Reducers.Contains(source.Evolution);
    internal string Stream => stream;
    internal string EntityType => projection.EntityType;
    internal string Schema => mapping.Table.SchemaName!.Value.Value;

    static EntityStreamEntry Decode(byte[] bytes, string digest, string entityType, string partition, string id, long position, Guid? changeId = null)
    {
        if (EntityStorageJson.Hash(bytes) != digest)
            throw new EntityStreamIntegrityException("Invalid entity event digest.");
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes, EntityStorageJson.Options);
            if (envelope is { Format: 1, Action: { } entry } && envelope.Entity == entityType &&
                envelope.Partition == partition && envelope.Id == id && entry.Position == position)
            {
                if (changeId.HasValue && changeId != envelope.ChangeId)
                    throw new EntityStreamIntegrityException("Event contradicts its indexed change ID.");
                return entry;
            }
        }
        catch (JsonException) { throw new EntityStreamIntegrityException("Invalid retained event encoding."); }
        throw new EntityStreamIntegrityException("Event contradicts stream identity.");
    }

    internal async Task<IReadOnlyList<RecordedEvent<TFact>>> ReadFacts<TEntity, TFact>(NpgsqlDataSource db,
        EntityEventRelation<TEntity, TFact> source, string partition, int maximumRows, CancellationToken ct,
        (string Id, Guid ChangeId)? match = null) where TEntity : notnull where TFact : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        var subject = match.HasValue ? "AND subject=$4 AND change_id=$5" : "";
        await using var read = db.CreateCommand($"""
            SELECT subject, position, occurred_at, body, digest FROM {stream}
            WHERE scope=$1 {subject} AND (convert_from(body,'UTF8')::jsonb -> 'action' -> 'reducer') = ANY($2::jsonb[])
            ORDER BY subject,position LIMIT $3
            """);
        read.Parameters.AddWithValue(partition);
        read.Parameters.AddWithValue(source.Revisions.Select(r =>
            JsonSerializer.Serialize(r.Source.Evolution, EntityStorageJson.Options)).ToArray());
        read.Parameters.AddWithValue(1L + maximumRows);
        if (match is { } key)
        {
            read.Parameters.AddWithValue(key.Id);
            read.Parameters.AddWithValue(key.ChangeId);
        }
        var materialize = ObservationMaterializer.PrepareJsonValue<TFact>();
        List<RecordedEvent<TFact>> facts = [];
        await using var rows = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var budget = MaxBytes;
        while (await rows.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = rows.GetString(0);
            var position = rows.GetInt64(1);
            var bytes = rows.GetFieldValue<byte[]>(3);
            if (match.HasValue && facts.Count != 0)
                throw new EntityStreamIntegrityException("Ambiguous event for this subject, action and evolution.");
            if (facts.Count == maximumRows || (budget -= bytes.Length) < 0)
                throw new InvalidOperationException("Event relation read budget exceeded.");
            var entry = Decode(bytes, rows.GetString(4), EntityType, partition, id, position, match?.ChangeId);
            ObservationValue value;
            try { value = source.Project(entry); }
            catch (InvalidOperationException error)
            {
                throw new EntityStreamIntegrityException("Invalid business event.", error);
            }
            if (materialize(value) is not { } payload)
                throw new EntityStreamIntegrityException("Invalid business event.");
            facts.Add(new(partition, id, position, rows.IsDBNull(2) ? null : rows.GetFieldValue<DateTimeOffset>(2), payload));
        }
        return facts;
    }
}
