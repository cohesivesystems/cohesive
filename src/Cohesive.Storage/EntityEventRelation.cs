using System.Linq.Expressions;
using Cohesive.Authoring;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Storage;

/// <summary>A named business event. Position is per subject within a partition. Old events can be undated.</summary>
public sealed record RecordedEvent<TFact>(string Partition, string Subject, long Position,
    DateTimeOffset? OccurredAt, [property: System.Diagnostics.CodeAnalysis.NotNull] TFact Payload) where TFact : notnull;

/// <summary>Exact evolution and payload contract selected from an event-sourced runtime.</summary>
public sealed record EventSourceDefinition(ExecutionDefinitionReference Evolution, ValueContract Payload);

/// <summary>A portable source of one registered event type. Openings and patches are never facts.</summary>
public sealed class EntityEventRelation<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    internal EntityEventRelation(DomainEntity<TEntity> entity, EventSourceDefinition definition) =>
        (Entity, Definition) = (entity, definition);

    /// <summary>Owner of the retained stream.</summary>
    public DomainEntity<TEntity> Entity { get; }

    /// <summary>Versioned source contract, including the exact evolution fingerprint.</summary>
    public EventSourceDefinition Definition { get; }

    /// <summary>Group by UTC recording day and sum one required integer payload field into a signed 64-bit total.</summary>
    public DailyEventSum<TEntity, TFact> SumByUtcDay(Expression<Func<TFact, long>> amount)
    {
        ArgumentNullException.ThrowIfNull(amount);
        var body = amount.Body;
        // Only a lossless integer widening is implicit in this projection.
        if (body is UnaryExpression { NodeType: ExpressionType.Convert, Method: null, Operand.Type: var type } cast
            && type == typeof(int)) body = cast.Operand;
        if (body is not MemberExpression { Expression: ParameterExpression } member ||
            member.Expression != amount.Parameters[0])
            throw new ArgumentException("Select one direct Int32 or Int64 event field.", nameof(amount));
        var clr = new ClrAuthoringContext();
        _ = clr.Shape<TFact>();
        var path = FieldPath.Capture(amount, clr.ResolveMemberPath);
        if (!path.TryGetDirectFieldName(out var name) || Definition.Payload.Type is not ObjectTypeRef obj ||
            !obj.Fields.Any(f => f.Name == name && f.Type is ScalarTypeRef { Kind: ScalarTypeKind.Int32 or ScalarTypeKind.Int64 }
                && f.Cardinality == FieldCardinality.Single && f.Presence == FieldPresence.Required
                && f.Nullability == FieldNullability.NonNullable))
            throw new ArgumentException("Expected a required integer in the event contract.", nameof(amount));
        return new(this, name);
    }
}

/// <summary>One UTC bucket in one partition.</summary>
public sealed record DailyEventTotal(DateOnly Day, long Total);

/// <summary>One selected, dated measure per event. Partition is fixed by the invocation.</summary>
public sealed record EventMeasure(string Subject, long Position, int UtcDayNumber, long Amount);

/// <summary>Append-only aggregate. The source selector and canonical grouped query are independent of placement.</summary>
public sealed class DailyEventSum<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    internal DailyEventSum(EntityEventRelation<TEntity, TFact> source, string field) =>
        (Source, Field) = (source, field);

    /// <summary>Exact event relation being aggregated.</summary>
    public EntityEventRelation<TEntity, TFact> Source { get; }

    /// <summary>Canonical, direct payload member selected for each measure.</summary>
    public string Field { get; }

    /// <summary>Relation IR over dated measures, also executable without a database.</summary>
    public RelationQuery<Unit, RelationQueryGroupedSum<int, long>[]> Query { get; } = RelationQuery.Expression()
        .Source<EventMeasure>().SumBy(e => e.UtcDayNumber, e => e.Amount)
        .BuildArrayQuery(new("entity-events/daily-sum"), new("DailyEventTotals"));

    /// <summary>Evaluate a single partition of typed facts. Duplicate positions and missing dates fail closed.</summary>
    public DailyEventTotal[] Evaluate(IEnumerable<RecordedEvent<TFact>> events, string partition,
        DateOnly? undatedDay = null, int maximumRows = 10_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        var measures = events.Where(e => e.Partition == partition).Select(e =>
        {
            var day = e.OccurredAt is { } at ? DateOnly.FromDateTime(at.UtcDateTime)
                : undatedDay ?? throw new InvalidOperationException("An undated event requires a certified day.");
            if (!ObservationValue.FromClrPropertyBag(e.Payload).TryGetProperty(Field, out var value))
                throw new InvalidOperationException("Missing event measure.");
            return new EventMeasure(e.Subject, e.Position, day.DayNumber, value.GetInt64());
        });
        return Query.EvaluateInMemory(default, rows => rows.BindRows(new ClrAuthoringContext().Shape<EventMeasure>(),
            measures, e => new { e.Subject, e.Position }), maximumRows)
            .OrderBy(row => row.Key).Select(row => new DailyEventTotal(DateOnly.FromDayNumber(row.Key), row.Total)).ToArray();
    }
}
