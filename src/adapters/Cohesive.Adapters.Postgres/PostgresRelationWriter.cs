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
/// Executes a frozen relation write plan against shared PostgreSQL rows. Transactions protect
/// subject identities and the relation keys they read or replace. The caller commits the decision together with application effects.
/// </summary>
public sealed class PostgresRelationWriter<T, TInput, TOutcome> where T : notnull
{
    readonly RelationWriter<T, TInput, TOutcome> rules;
    readonly string scope;

    /// <summary>Use one stable scope and identical rules across every participating host.</summary>
    public PostgresRelationWriter(string scope, RelationWritePlan<T, TInput, TOutcome> plan, T initial)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(initial);
        this.scope = scope;
        rules = plan.Open(initial);
    }

    /// <summary>Install once at deployment with schema creation privileges.</summary>
    public static async Task InstallAsync(NpgsqlDataSource database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var command = database.CreateCommand("""
            create table if not exists public.cohesive_relation_rows_v1 (
                scope text collate "C" not null, source text collate "C" not null,
                id text collate "C" not null, payload jsonb not null,
                primary key(scope,source,id));
            -- Only text keys and an existing JSONB value are wrapped, with no session-dependent casts.
            create or replace function public.cohesive_relation_path_v1(text, text, jsonb)
                returns jsonb language sql immutable strict parallel safe as $path$
                select pg_catalog.jsonb_build_object($1, pg_catalog.jsonb_build_object($2, $3))
                $path$;
            create index if not exists cohesive_relation_rows_v1_scoped
                on public.cohesive_relation_rows_v1 using gin(
                    public.cohesive_relation_path_v1(scope,source,payload) jsonb_path_ops);
            drop index if exists public.cohesive_relation_rows_v1_payload;
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    async Task<ObservationValue?> ReadForWrite(NpgsqlTransaction tx, string source, string key, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (tx.Connection is null || tx.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new ArgumentException("An active READ COMMITTED transaction is required.", nameof(tx));
        // SQL SET TRANSACTION can override the isolation level Npgsql requested.
        await using var isolation = new NpgsqlCommand("show transaction_isolation", tx.Connection, tx);
        if (await isolation.ExecuteScalarAsync(token) is not "read committed")
            throw new ArgumentException("The database transaction must use READ COMMITTED.", nameof(tx));
        // Shared for compatibility with the original exclusive scope gate. A separate identity
        // lock covers concurrent creation as well as updates before we know the relation keys.
        await Lock(tx, scope, false, token);
        await Lock(tx, JsonSerializer.Serialize(new[] { scope, source, key }), true, token);
        await using var read = new NpgsqlCommand("""
            select payload::text from public.cohesive_relation_rows_v1 where scope=$1 and source=$2 and id=$3
            """, tx.Connection, tx);
        read.Parameters.AddWithValue(scope);
        read.Parameters.AddWithValue(source);
        read.Parameters.AddWithValue(key);
        return await read.ExecuteScalarAsync(token) is string current
            ? JsonSerializer.Deserialize<ObservationValue>(current) : null;
    }

    static async Task Lock(NpgsqlTransaction tx, string identity, bool exclusive, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(exclusive
            ? "select pg_advisory_xact_lock(hashtextextended($1, 1245))"
            : "select pg_advisory_xact_lock_shared(hashtextextended($1, 1245))", tx.Connection, tx);
        command.Parameters.AddWithValue(identity);
        await command.ExecuteNonQueryAsync(token);
    }

    async Task Coordinate(NpgsqlTransaction tx, string source, ObservationValue? previous,
        ObservationValue proposed, IEnumerable<RelationInvariant<T>> checks, CancellationToken token)
    {
        // Source locks protect scans. Bucket locks protect both positive and absent matches.
        // Merge requests before acquisition so a peer check never upgrades a shared bucket lock.
        var sets = new SortedDictionary<string, bool>(StringComparer.Ordinal) { [source] = false };
        var buckets = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        void Bucket(string table, string field, string value, bool exclusive)
        {
            var id = JsonSerializer.Serialize(new[] { scope, table, field, value });
            buckets[id] = exclusive || buckets.GetValueOrDefault(id);
        }

        foreach (var (table, field) in rules.IndexedFields)
        {
            if (table != source) continue;
            if (previous is { } old && RelationEquality.Key(old, field) is { } prior)
                Bucket(table, field, prior, true);
            if (RelationEquality.Key(proposed, field) is { } next)
                Bucket(table, field, next, true);
        }
        foreach (var check in checks)
        {
            if (check.Correlation.Equality is { } eq && RelationEquality.Key(proposed, eq.Proposed) is { } key)
                Bucket(check.SourceId, eq.Related, key, false);
            else
                sets[check.SourceId] = true;
        }
        foreach (var (table, exclusive) in sets)
            await Lock(tx, JsonSerializer.Serialize(new[] { scope, table }), exclusive, token);
        foreach (var (id, exclusive) in buckets)
            await Lock(tx, id, exclusive, token);
        // Matches runs in a new READ COMMITTED statement after the last wait.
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

    /// <summary>Protect old and new lookup keys while replacing a reference fact.</summary>
    public async Task PutAsync<TRow>(NpgsqlTransaction tx, DomainEntity<TRow> source, string key, TRow row,
        CancellationToken cancellationToken = default) where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(row);
        var id = rules.ReferenceId(source);
        var current = await ReadForWrite(tx, id, key, cancellationToken);
        var proposed = ObservationValue.FromObject(row);
        await Coordinate(tx, id, current, proposed, [], cancellationToken);
        await Save(tx, id, key, proposed, cancellationToken);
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
            command.CommandText += " and public.cohesive_relation_path_v1(scope,source,payload)" +
                " @> public.cohesive_relation_path_v1($1,$2,$3::jsonb)";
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
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var checks = rules.InvariantsFor(command);
        var current = await ReadForWrite(tx, rules.Table, key, cancellationToken);
        var decision = rules.Propose(command, current, input, invocation);
        if (decision.Accepted is null) return decision;
        var proposed = ObservationValue.FromObject(decision.Accepted.State);
        await Coordinate(tx, rules.Table, current, proposed, checks, cancellationToken);
        foreach (var rule in checks)
            if (await Matches(tx, rule, key, proposed, cancellationToken) != rule.RequireMatch)
                return new(decision.Before, null, rule.Name);
        await Save(tx, rules.Table, key, proposed, cancellationToken);
        return decision;
    }
}
