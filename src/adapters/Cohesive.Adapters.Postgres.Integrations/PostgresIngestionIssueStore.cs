using System.Security.Cryptography;
using System.Text;
using Cohesive.Integrations;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>One durable issue per consumer, record and revision. Read and write on the primary.</summary>
public sealed class PostgresIngestionIssueStore(NpgsqlDataSource database) : IIngestionIssueStore
{
    internal NpgsqlDataSource Database { get; } = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Install before starting feeds. Retain receipts throughout the source replay horizon.</summary>
    public static async Task MigrateAsync(NpgsqlDataSource database, CancellationToken ct = default)
    {
        await using var command = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS public.cohesive_ingestion_issues (
                scope_hash bytea NOT NULL,
                scope text COLLATE "C" NOT NULL,
                record_id text COLLATE "C" NOT NULL,
                revision bigint NOT NULL,
                reason text NOT NULL,
                resolved boolean NOT NULL DEFAULT false,
                PRIMARY KEY(scope_hash, record_id, revision)
            )
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    NpgsqlCommand Bind(IngestionIssueKey key, string sql)
    {
        var scope = IngestionLedgerDocuments.ScopeId(key.Address).Value;
        var command = Database.CreateCommand(sql);
        command.Parameters.AddWithValue(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        command.Parameters.AddWithValue(key.RecordId);
        command.Parameters.AddWithValue(key.Revision);
        command.Parameters.AddWithValue(scope);
        return command;
    }

    /// <inheritdoc />
    public async ValueTask RecordAsync(IngestionIssueKey key, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var insert = Bind(key, """
            INSERT INTO public.cohesive_ingestion_issues(scope_hash, record_id, revision, scope, reason)
            VALUES ($1,$2,$3,$4,$5) ON CONFLICT (scope_hash, record_id, revision) DO NOTHING
            """);
        insert.Parameters.AddWithValue(reason);
        if (await insert.ExecuteNonQueryAsync(ct) == 0 && await FindAsync(key, ct) is null)
            throw new InvalidOperationException("Unable to confirm prior issue for this consumer.");
    }

    const string Match = "scope_hash=$1 AND record_id=$2 AND revision=$3 AND scope=$4";

    /// <inheritdoc />
    public async ValueTask ResolveAsync(IngestionIssueKey key, CancellationToken ct)
    {
        await using var update = Bind(key,
            "UPDATE public.cohesive_ingestion_issues SET resolved=true WHERE NOT resolved AND " + Match);
        await update.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask<IngestionIssue?> FindAsync(IngestionIssueKey key, CancellationToken ct)
    {
        await using var read = Bind(key, "SELECT reason, resolved FROM public.cohesive_ingestion_issues WHERE " + Match);
        await using var reader = await read.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetBoolean(1)) : null;
    }
}
