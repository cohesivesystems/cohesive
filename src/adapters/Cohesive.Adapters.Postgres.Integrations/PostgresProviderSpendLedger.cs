using System.Data;
using Cohesive.Integrations.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Durable per-resource quota and spend. One current balance and one retained debit per wire key.</summary>
/// <remarks>Use the primary. Short independent transactions serialize on one resource, never across provider I/O.
/// Keep debits through the entire replay horizon. Provision with MigrateAsync before starting delivery.</remarks>
public sealed class PostgresProviderSpendLedger : IProviderSpendLedger
{
    readonly NpgsqlDataSource database;

    /// <summary>Connect to the shared charge authority.</summary>
    /// <param name="database">Primary PostgreSQL data source.</param>
    /// <exception cref="ArgumentNullException">Missing data source.</exception>
    public PostgresProviderSpendLedger(NpgsqlDataSource database) =>
        this.database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Provision balances and immutable key identities before dispatch.</summary>
    /// <param name="ct">Cancels setup.</param>
    /// <returns>Completion of the idempotent installation.</returns>
    /// <exception cref="NpgsqlException">Storage or migration failure.</exception>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var command = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS public.cohesive_provider_balances (
                resource text COLLATE "C" PRIMARY KEY,
                period bigint NOT NULL CHECK (period > 0),
                quota integer NOT NULL CHECK (quota > 0),
                cap bigint NOT NULL CHECK (cap > 0),
                used integer NOT NULL DEFAULT 0 CHECK (used BETWEEN 0 AND quota),
                spent bigint NOT NULL DEFAULT 0 CHECK (spent BETWEEN 0 AND cap)
            );
            CREATE TABLE IF NOT EXISTS public.cohesive_provider_debits (
                resource text COLLATE "C" REFERENCES public.cohesive_provider_balances,
                wire_key text COLLATE "C" NOT NULL,
                period bigint NOT NULL,
                price bigint NOT NULL CHECK (price > 0),
                refused boolean NOT NULL DEFAULT false,
                PRIMARY KEY(resource, wire_key)
            );
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryHoldAsync(string resource, string key, long price, long period,
        ProviderAllowance allowance, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(allowance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(price);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        RequireIndependentTransaction();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // ON CONFLICT locks the current balance even if the WHERE predicate is false.
        await using var open = new NpgsqlCommand("""
            INSERT INTO public.cohesive_provider_balances AS b(resource, period, quota, cap)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (resource) DO UPDATE SET period = excluded.period, quota = excluded.quota,
                cap = excluded.cap, used = 0, spent = 0 WHERE b.period < excluded.period
            """, connection, tx);
        open.Parameters.AddWithValue(resource);
        open.Parameters.AddWithValue(period);
        open.Parameters.AddWithValue(allowance.Quota);
        open.Parameters.AddWithValue(allowance.Spend);
        await open.ExecuteNonQueryAsync(ct);

        await using var find = new NpgsqlCommand("""
            SELECT b.period, b.quota, b.cap, d.price
            FROM public.cohesive_provider_balances b LEFT JOIN public.cohesive_provider_debits d
              ON d.resource=b.resource AND d.wire_key=$2 WHERE b.resource=$1
            """, connection, tx);
        find.Parameters.AddWithValue(resource);
        find.Parameters.AddWithValue(key);
        bool replay;
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Missing provider balance.");
            var current = reader.GetInt64(0);
            if (current == period && (reader.GetInt32(1) != allowance.Quota || reader.GetInt64(2) != allowance.Spend))
                throw new InvalidOperationException("Provider allowance changed within a period.");
            replay = !reader.IsDBNull(3);
            if (replay && reader.GetInt64(3) != price)
                throw new InvalidOperationException("Provider key already holds another price.");
            if (!replay && current > period) return false;
        }
        if (!replay)
        {
            await using var debit = new NpgsqlCommand("""
                WITH charged AS (
                    UPDATE public.cohesive_provider_balances SET used=used+1, spent=spent+$3
                    WHERE resource=$1 AND used<quota AND $3<=cap-spent RETURNING period
                )
                INSERT INTO public.cohesive_provider_debits(resource, wire_key, period, price)
                SELECT $1, $2, period, $3 FROM charged
                """, connection, tx);
            debit.Parameters.AddWithValue(resource);
            debit.Parameters.AddWithValue(key);
            debit.Parameters.AddWithValue(price);
            if (await debit.ExecuteNonQueryAsync(ct) == 0) return false;
        }
        await tx.CommitAsync(ct);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask RefuseAsync(string resource, string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        RequireIndependentTransaction();
        // A late refusal belongs only to the period that funded it. A second proof cannot credit twice.
        await using var command = database.CreateCommand("""
            WITH credit AS (
                UPDATE public.cohesive_provider_debits SET refused=true
                WHERE resource=$1 AND wire_key=$2 AND NOT refused RETURNING price, period
            ), applied AS (
                UPDATE public.cohesive_provider_balances b SET spent=b.spent-credit.price
                FROM credit WHERE b.resource=$1 AND b.period=credit.period
            )
            SELECT EXISTS (SELECT 1 FROM public.cohesive_provider_debits WHERE resource=$1 AND wire_key=$2)
            """);
        command.Parameters.AddWithValue(resource);
        command.Parameters.AddWithValue(key);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Cannot credit a missing provider key.");
    }

    static void RequireIndependentTransaction()
    {
        if (System.Transactions.Transaction.Current != null)
            throw new InvalidOperationException("Provider charges require independent commits.");
    }
}
