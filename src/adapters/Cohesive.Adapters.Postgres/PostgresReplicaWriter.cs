using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Applies ordered full images to one partition of a mapped PostgreSQL replica.</summary>
/// <remarks>The caller owns the transaction and the delivery inbox. Writes select PostgreSQL's
/// replica trigger mode for the remainder of that transaction. Use a dedicated replica transaction
/// with permission to set session_replication_role. Each applied update increments the local
/// version, so the caller must claim the delivery identity before invoking the writer.</remarks>
public sealed class PostgresReplicaWriter<T> where T : notnull
{
    readonly EntityDefinition definition;
    readonly PostgresEntityRepositoryMapping mapping;
    readonly string? partition;
    readonly string upsert;
    readonly string delete;

    /// <summary>Checks the mapping and prepares SQL once for this subscriber partition.</summary>
    public PostgresReplicaWriter(DomainEntity<T> entity, PostgresEntityRepositoryMapping mapping, string partition)
        : this(entity?.Definition ?? throw new ArgumentNullException(nameof(entity)), mapping, partition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
    }

    /// <summary>Creates a writer for a globally keyed replica whose partition key is its identity.</summary>
    public static PostgresReplicaWriter<T> ForIdentityPartition(DomainEntity<T> entity, PostgresEntityRepositoryMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (mapping.IdentityField != mapping.PartitionField)
            throw new ArgumentException("A globally keyed replica requires its identity as the partition field.", nameof(mapping));
        ArgumentNullException.ThrowIfNull(entity);
        return new(entity.Definition, mapping, null);
    }

    internal PostgresReplicaWriter(EntityDefinition definition, PostgresEntityRepositoryMapping mapping, string? partition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(mapping);
        PostgresEntityRepository.ValidateMapping(definition, mapping);
        this.definition = definition;
        this.partition = partition;
        this.mapping = mapping;
        var dialect = PostgresSqlDialect.Instance;
        var table = mapping.Table.ToSql(dialect);
        var id = mapping.FieldByName[mapping.IdentityField].Column.ToSql(dialect);
        var scope = mapping.FieldByName[mapping.PartitionField].Column.ToSql(dialect);
        var version = mapping.VersionColumn.ToSql(dialect);
        var columns = mapping.Fields.Select(f => f.Column.ToSql(dialect)).ToArray();
        var parameters = Enumerable.Range(1, columns.Length).Select(i => "$" + i);
        var assignments = columns.Where(c => c != id && c != scope).Select(c => $"{c}=EXCLUDED.{c}")
            .Append($"{version}=target.{version}+1");
        var key = scope == id ? id : $"{scope}, {id}";
        upsert = $"INSERT INTO {table} AS target ({string.Join(", ", columns)}, {version}) " +
            $"VALUES ({string.Join(", ", parameters)}, 0) ON CONFLICT ({key}) DO UPDATE SET {string.Join(", ", assignments)}";
        delete = $"DELETE FROM {table} WHERE {scope}=$1 AND {id}=$2";
    }

    /// <summary>Validates a complete image, then inserts at version zero or advances the stored version once.</summary>
    public async Task UpsertAsync(NpgsqlTransaction transaction, T image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var observed = ObservationValue.FromObject(image);
        var id = observed.GetProperty(mapping.IdentityField).GetRequiredString();
        var state = definition.CreateState(id, observed.Fields!);
        if (partition is not null && state.Observation.GetField(mapping.PartitionField).GetRequiredString() != partition)
            throw new ArgumentException("Replica image belongs to a different partition.", nameof(image));
        await using var command = Command(transaction, upsert);
        foreach (var field in mapping.Fields)
        {
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = PostgresRelationQueryScalarCatalog.ToNpgsqlDbType(field.ScalarType, array: false),
                Value = PostgresEntityRepository.ToPostgresValue(state.Observation.GetField(field.FieldName), field)
            });
        }
        await ApplyAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the row by mapped identity in this partition. An absent row stays absent.</summary>
    public async Task DeleteAsync(NpgsqlTransaction transaction, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var command = Command(transaction, delete);
        command.Parameters.AddWithValue(partition ?? id);
        command.Parameters.AddWithValue(id);
        await ApplyAsync(command, cancellationToken).ConfigureAwait(false);
    }

    static NpgsqlCommand Command(NpgsqlTransaction transaction, string sql)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return new(sql, transaction.Connection ?? throw new InvalidOperationException("Replica writes require an active transaction."), transaction);
    }

    static async Task ApplyAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var role = new NpgsqlCommand("SET LOCAL session_replication_role=replica", command.Connection, command.Transaction);
        await role.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
