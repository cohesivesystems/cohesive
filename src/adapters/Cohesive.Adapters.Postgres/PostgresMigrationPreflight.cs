using System.Data;
using Cohesive.Prelude;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Server-side preparation of a trusted text command on an explicitly supplied validation database.</summary>
public static class PostgresMigrationPreflight
{
    /// <summary>Ask PostgreSQL to parse and describe the command. Never execute it or run preceding DDL.</summary>
    /// <remarks>Use a disposable database at the required schema version. The original connection and transaction
    /// are ignored. This does not test data, execution privileges, effects, or idempotence. Keep ordinary export offline.</remarks>
    /// <exception cref="ArgumentException">The migration is not a text command.</exception>
    /// <exception cref="PreparationException">PostgreSQL rejected the command during preparation.</exception>
    public static async Task PrepareAsync(NpgsqlDataSource validationDatabase, NpgsqlCommand migration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validationDatabase);
        ArgumentNullException.ThrowIfNull(migration);
        if (migration.CommandType != CommandType.Text)
            throw new ArgumentException("Supply a text migration command.", nameof(migration));
        ArgumentException.ThrowIfNullOrWhiteSpace(migration.CommandText);
        await using var connection = await validationDatabase.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var probe = connection.CreateCommand();
        probe.CommandText = migration.CommandText;
        foreach (NpgsqlParameter parameter in migration.Parameters)
            probe.Parameters.Add(parameter.Clone());
        try
        {
            await probe.PrepareAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState.StartsWith("42", StringComparison.Ordinal))
        {
            // SQL, bindings, server text and provider details can contain application data.
            throw new MigrationRejected(error);
        }
    }

    sealed class MigrationRejected(PostgresException error)
        : PreparationException("migration", "postgres.migration." + error.SqlState,
            $"PostgreSQL rejected migration preparation (SQLSTATE {error.SqlState}). " +
            (error.SqlState == PostgresErrorCodes.SyntaxError
                ? "Check syntax. Keep DDL and positional parameter statements in separate commands."
                : "Check the validation schema, object names, types and privileges."), error);
}
