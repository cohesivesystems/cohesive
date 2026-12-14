using System.Text.Json;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Adapters.Postgres;

/// <summary>Shared physical defaults for flat entities. Names refer to canonical serialized fields.</summary>
/// <remarks>Explicit selectors override defaults. Tables, constraints and migration policy remain explicit.</remarks>
public sealed class PostgresEntityMappingConvention(JsonNamingPolicy columns, string identityField = "id",
    string partitionField = "partition", string? partitionColumn = null)
{
    readonly JsonNamingPolicy naming = columns ?? throw new ArgumentNullException(nameof(columns));
    internal string Identity { get; } = Guard.RequireNotNullOrWhiteSpace(identityField);
    internal string Partition { get; } = Guard.RequireNotNullOrWhiteSpace(partitionField);

    internal string Column(string field, string partition) =>
        field == partition && partitionColumn is not null ? partitionColumn : naming.ConvertName(field);

    /// <summary>Starts an independent mapping. Build validates all inferred and explicit columns together.</summary>
    public PostgresEntityRepositoryMappingBuilder<T> For<T>(DomainEntity<T> entity, string schema, string table)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        return new PostgresEntityRepositoryMappingBuilder<T>(entity.Definition, this).Table(schema, table);
    }
}
