using System.Data;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Integrations;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Read the latest receipt and only matching open issues at one PostgreSQL snapshot.</summary>
internal sealed class PostgresCursorCoverageReader(NpgsqlDataSource database) : ICursorCoverageReader
{
    readonly NpgsqlDataSource source = database ?? throw new ArgumentNullException(nameof(database));

    public async ValueTask<CursorCoverageReport?> ReadAsync(CursorCoverage coverage, DateTimeOffset asOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        coverage.ValidateAsOf(asOf);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using var latest = new NpgsqlCommand { Connection = connection, Transaction = tx };
        var entry = await PostgresIngestionLedger.ReadLatestAsync(latest, coverage.Address, ct);
        if (coverage.ProcessedKeys(entry) is not { } keys) return null;
        var open = new Dictionary<IngestionIssueKey, IngestionIssue>();
        if (!keys.IsEmpty)
        {
            var ids = new string[keys.Length];
            var revisions = new long[keys.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                ids[i] = keys.Span[i].RecordId;
                revisions[i] = keys.Span[i].Revision;
            }
            var scope = IngestionLedgerDocuments.ScopeId(coverage.Address).Value;
            await using var lookup = new NpgsqlCommand("""
                SELECT k.ordinality, i.reason
                FROM unnest($3::text[], $4::bigint[]) WITH ORDINALITY AS k(record_id, revision, ordinality)
                JOIN public.cohesive_ingestion_issues i ON i.record_id=k.record_id AND i.revision=k.revision
                WHERE i.scope_hash=$1 AND i.scope=$2 AND NOT i.resolved
                """, connection, tx);
            lookup.Parameters.AddWithValue(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
            lookup.Parameters.AddWithValue(scope);
            lookup.Parameters.AddWithValue(ids);
            lookup.Parameters.AddWithValue(revisions);
            await using var rows = await lookup.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                open.Add(keys.Span[checked((int)rows.GetInt64(0)) - 1], new(rows.GetString(1), Resolved: false));
        }
        await tx.CommitAsync(ct);
        return coverage.Evaluate(entry, open, asOf);
    }
}
