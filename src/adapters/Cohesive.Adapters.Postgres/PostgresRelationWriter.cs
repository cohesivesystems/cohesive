using System.Data;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.Execution;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>
/// Executes a frozen relation write plan against shared PostgreSQL rows. All mutations in a scope
/// use the same transaction gate. The caller commits the decision together with application effects.
/// </summary>
public sealed class PostgresRelationWriter<T, TInput, TOutcome> where T : notnull
{
    readonly RelationWriter<T, TInput, TOutcome> rules;
    readonly string scope;

    /// <summary>Use one stable scope and identical rules across every participating host.</summary>
    public PostgresRelationWriter(string scope, RelationWritePlan<T, TInput, TOutcome> plan, T initial)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        this.scope = scope;
        rules = plan.Open(initial);
    }

    /// <summary>Install once at deployment with schema creation privileges.</summary>
    public static async Task InstallAsync(NpgsqlDataSource database, CancellationToken cancellationToken = default)
    {
        await using var command = database.CreateCommand("""
            create table if not exists public.cohesive_relation_rows_v1 (
                scope text collate "C" not null, source text collate "C" not null,
                id text collate "C" not null, payload jsonb not null,
                primary key(scope,source,id));
            create index if not exists cohesive_relation_rows_v1_payload
                on public.cohesive_relation_rows_v1 using gin(payload jsonb_path_ops);
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    async Task Gate(NpgsqlTransaction tx, string key, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (tx.Connection is null || tx.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new ArgumentException("An active READ COMMITTED transaction is required.", nameof(tx));
        // SQL SET TRANSACTION can override the isolation level Npgsql requested.
        await using var isolation = new NpgsqlCommand("show transaction_isolation", tx.Connection, tx);
        if (await isolation.ExecuteScalarAsync(token) is not "read committed")
            throw new ArgumentException("The database transaction must use READ COMMITTED.", nameof(tx));
        // A separate statement after the wait must see the preceding writer's commit, even for an empty set.
        await using var command = new NpgsqlCommand(
            "select pg_advisory_xact_lock(hashtextextended($1, 1245))", tx.Connection, tx);
        command.Parameters.AddWithValue(scope);
        await command.ExecuteNonQueryAsync(token);
    }

    async Task Save(NpgsqlTransaction tx, string source, string key, ObservationValue row, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            insert into public.cohesive_relation_rows_v1(scope,source,id,payload) values ($1,$2,$3,$4::jsonb)
            on conflict(scope,source,id) do update set payload=excluded.payload
            """, tx.Connection, tx);
        command.Parameters.AddWithValue(scope);
        command.Parameters.AddWithValue(source);
        command.Parameters.AddWithValue(key);
        command.Parameters.AddWithValue(JsonSerializer.Serialize(row));
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Replace a reference fact under the same gate used by subject transitions.</summary>
    public async Task PutAsync<TRow>(NpgsqlTransaction tx, DomainEntity<TRow> source, string key, TRow row,
        CancellationToken cancellationToken = default) where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(row);
        var id = rules.ReferenceId(source);
        await Gate(tx, key, cancellationToken);
        await Save(tx, id, key, ObservationValue.FromObject(row), cancellationToken);
    }

    async Task<bool> Matches(NpgsqlTransaction tx, RelationInvariant<T> rule, string key,
        ObservationValue proposed, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select payload::text from public.cohesive_relation_rows_v1 where scope=$1 and source=$2
            """, tx.Connection, tx);
        command.Parameters.AddWithValue(scope);
        command.Parameters.AddWithValue(rule.SourceId);
        if (rule.Correlation.Equality is { } eq && RelationEquality.Key(proposed, eq.Proposed) is { } value)
        {
            command.CommandText += " and payload @> $3::jsonb";
            command.Parameters.AddWithValue(JsonSerializer.Serialize(new Dictionary<string, string> { [eq.Related] = value }));
        }
        if (rule.SourceId == rules.Table)
        {
            command.Parameters.AddWithValue(key);
            command.CommandText += $" and id <> ${command.Parameters.Count}";
        }
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (rule.Correlation.Matches(proposed, JsonSerializer.Deserialize<ObservationValue>(reader.GetString(0))))
                return true;
        return false;
    }

    /// <summary>Stage an accepted replacement. Roll back on errors and only report success after commit.</summary>
    public async Task<RelationWriteResult<T, TOutcome>> ExecuteAsync(NpgsqlTransaction tx, string command,
        string key, TInput input, ActivationId invocation, CancellationToken cancellationToken = default)
    {
        await Gate(tx, key, cancellationToken);
        await using var read = new NpgsqlCommand("""
            select payload::text from public.cohesive_relation_rows_v1 where scope=$1 and source=$2 and id=$3
            """, tx.Connection, tx);
        read.Parameters.AddWithValue(scope);
        read.Parameters.AddWithValue(rules.Table);
        read.Parameters.AddWithValue(key);
        var current = await read.ExecuteScalarAsync(cancellationToken) as string;
        var decision = rules.Propose(command,
            current is null ? null : JsonSerializer.Deserialize<ObservationValue>(current), input, invocation);
        if (decision.Accepted is null) return decision;
        var proposed = ObservationValue.FromObject(decision.Accepted.State);
        foreach (var rule in rules.InvariantsFor(command))
            if (await Matches(tx, rule, key, proposed, cancellationToken) != rule.RequireMatch)
                return new(decision.Before, null, rule.Name);
        await Save(tx, rules.Table, key, proposed, cancellationToken);
        return decision;
    }
}
