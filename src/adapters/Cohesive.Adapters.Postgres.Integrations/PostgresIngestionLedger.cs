using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Execution;
using Cohesive.Integrations;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Append-only progress and original receipts. One committed document is both the
/// receipt for a publication and the checkpoint for its revision. Use a primary database.</summary>
/// <remarks>Only ledger advancement is atomic. A sink committed before a crash must tolerate
/// replay. Retain the log for the whole recovery horizon. Do not run multiple source owners.</remarks>
public sealed class PostgresIngestionLedger(NpgsqlDataSource database) : IIngestionLedger
{
    internal NpgsqlDataSource Database { get; } = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Create the log before starting consumers. The runtime requires SELECT and INSERT.</summary>
    public static async Task MigrateAsync(NpgsqlDataSource database, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var command = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS public.cohesive_ingestion_receipts (
                scope bytea NOT NULL,
                revision bigint NOT NULL CHECK (revision > 0),
                publication bytea NOT NULL,
                document text NOT NULL,
                PRIMARY KEY (scope, revision),
                UNIQUE (scope, publication)
            )
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    // Bound index width even for four 1 KiB components. Always check the complete address on read.
    static byte[] Scope(IngestionLedgerAddress address) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(IngestionLedgerDocuments.ScopeId(address).Value));

    const string Latest = """
        SELECT revision, publication, document FROM public.cohesive_ingestion_receipts
        WHERE scope = $1 ORDER BY revision DESC LIMIT 1
        """;
    const string Original = """
        SELECT revision, publication, document FROM public.cohesive_ingestion_receipts
        WHERE scope = $1 AND publication = $2
        """;

    /// <inheritdoc />
    public async ValueTask<IngestionLedgerEntry?> ReadAsync(IngestionLedgerAddress address, CancellationToken cancellationToken)
    {
        await using var command = Database.CreateCommand();
        return await ReadLatestAsync(command, address, cancellationToken);
    }

    internal static async ValueTask<IngestionLedgerEntry?> ReadLatestAsync(NpgsqlCommand command,
        IngestionLedgerAddress address, CancellationToken cancellationToken)
    {
        command.CommandText = Latest;
        command.Parameters.AddWithValue(Scope(address));
        return (await ReadReceipt(command, address, cancellationToken))?.Entry;
    }

    static async Task<IngestionLedgerReceipt?> ReadReceipt(NpgsqlCommand command, IngestionLedgerAddress address, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var receipt = IngestionLedgerDocuments.ReadCommittedReceipt(reader.GetString(2));
        if (receipt.Entry.Address != address || receipt.Entry.Revision != reader.GetInt64(0)
            || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(receipt.Advance.RevisionId.Value)))
            throw new InvalidDataException("Ingestion receipt does not match its storage key.");
        return receipt;
    }

    /// <inheritdoc />
    public async ValueTask<IngestionLedgerResult> AdvanceAsync(ExecutionDefinitionDocument advance, CancellationToken cancellationToken)
    {
        var validation = IngestionLedgerDocuments.TryRead(advance, out var proposal);
        if (!validation.IsValid) throw new ArgumentException(validation.Diagnostics[0].Code, nameof(advance));
        var address = proposal!.Address;
        var scope = Scope(address);
        var id = Encoding.UTF8.GetBytes(proposal.Publication.PublicationId);
        await using var db = await Database.OpenConnectionAsync(cancellationToken);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Serialize even the first insert. Subsequent statements take a fresh snapshot after the lock.
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", db, tx);
        gate.Parameters.AddWithValue(BinaryPrimitives.ReadInt64BigEndian(scope));
        await gate.ExecuteNonQueryAsync(cancellationToken);

        await using var lookup = new NpgsqlCommand(Original, db, tx);
        lookup.Parameters.AddWithValue(scope);
        lookup.Parameters.AddWithValue(id);
        var original = await ReadReceipt(lookup, address, cancellationToken);
        await using var latest = new NpgsqlCommand(Latest, db, tx);
        latest.Parameters.AddWithValue(scope);
        var current = original is null ? (await ReadReceipt(latest, address, cancellationToken))?.Entry : null;
        var result = IngestionLedgerReduction.Evaluate(current, original, advance);
        if (result.Disposition != IngestionLedgerDisposition.Advanced) return result;

        await using var insert = new NpgsqlCommand("""
            INSERT INTO public.cohesive_ingestion_receipts(scope, revision, publication, document)
            VALUES ($1, $2, $3, $4)
            """, db, tx);
        insert.Parameters.AddWithValue(scope);
        insert.Parameters.AddWithValue(result.Receipt!.Entry.Revision);
        insert.Parameters.AddWithValue(id);
        insert.Parameters.AddWithValue(ExecutionDefinitionJsonSerializer.Serialize(advance));
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Ingestion advance was not inserted.");
        await tx.CommitAsync(cancellationToken);
        return result;
    }
}
