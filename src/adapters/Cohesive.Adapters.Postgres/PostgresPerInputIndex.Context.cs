using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Transaction-local metadata for a source change. Use a stable low-cardinality writer name.</summary>
public sealed record PublicationTag(string Prefix, string Traceparent, string Version, string Writer, DateTimeOffset StartedAt)
{
    /// <summary>Build a tag from one traceparent and an opaque nonempty source version.
    /// Missing or malformed context returns null so the business write can proceed untagged.</summary>
    public static PublicationTag? FromHeaders(string prefix, string? traceparent, string? version,
        string writer, DateTimeOffset startedAt) =>
        PublicationContext.TryParseTraceparent(traceparent, out _) && !string.IsNullOrEmpty(version)
            ? new(prefix, traceparent!, version, writer, startedAt) : null;
}

/// <summary>Source of a tagged write. Treat trace and version as untrusted data, never as metric labels.</summary>
public sealed partial record PublicationContext(string Writer, string Kind, string Traceparent, string Version)
{
    // Keep the wire shape identical for API writes and the PostgreSQL trigger used by external writers.
    internal const string TraceShape = "00-[0-9a-f]{32}-[0-9a-f]{16}-0[01]";

    [GeneratedRegex(@"\A" + TraceShape + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex TracePattern();

    /// <summary>Accept lowercase version 00 traceparents with nonzero ids and flags 00 or 01.
    /// A valid unsampled context returns true with sampled=false.</summary>
    public static bool TryParseTraceparent(string? value, out bool sampled)
    {
        sampled = false;
        if (value is not { Length: 55 } || !TracePattern().IsMatch(value) ||
            !value.AsSpan(3, 32).ContainsAnyExcept('0') || !value.AsSpan(36, 16).ContainsAnyExcept('0'))
            return false;
        sampled = value[^1] == '1';
        return true;
    }

    /// <summary>True for a valid sampled trace. Unsampled edits still produce publication metrics.</summary>
    public bool IsSampled() => TryParseTraceparent(Traceparent, out var sampled) && sampled;

    internal static void Validate(string name)
    {
        if (!Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{0,62}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Expected a simple lowercase PostgreSQL name.", nameof(name));
    }

    /// <summary>Run one command on an owned connection and transaction, optionally tagging its writes.
    /// Commit only after successful completion. Exceptions propagate and disposal rolls back uncommitted work.</summary>
    /// <remarks>The callback binds parameters and executes the supplied command. Return a materialized value.
    /// Do not commit, dispose, or retain the command or return a live reader. No automatic retries.
    /// For a caller-owned transaction use SetAsync instead.</remarks>
    public static async Task<T> ExecuteTaggedAsync<T>(NpgsqlDataSource db, string sql, PublicationTag? tag,
        Func<NpgsqlCommand, CancellationToken, Task<T>> execute, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(execute);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (tag is not null)
            await SetAsync(tx, tag.Prefix, tag.Traceparent, tag.Version, tag.Writer, tag.StartedAt, ct);
        await using var command = new NpgsqlCommand(sql, connection, tx);
        var result = await execute(command, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>Tag subsequent writes until transaction end. External writers may SET LOCAL
    /// prefix.traceparent and prefix.source_version and use the configured fallback writer.</summary>
    public static async Task SetAsync(NpgsqlTransaction tx, string prefix, string traceparent, string version,
        string writer, DateTimeOffset startedAt, CancellationToken ct = default)
    {
        Validate(prefix);
        Validate(writer);
        await using var cmd = new NpgsqlCommand($"""
            SELECT set_config('{prefix}.traceparent',$1,true), set_config('{prefix}.source_version',$2,true),
                   set_config('{prefix}.writer',$3,true), set_config('{prefix}.started_at',$4,true)
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue(traceparent);
        cmd.Parameters.AddWithValue(version);
        cmd.Parameters.AddWithValue(writer);
        cmd.Parameters.AddWithValue(startedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed partial class PostgresPerInputIndex<TResult>
{
    readonly SortedDictionary<string,string> labels = new(StringComparer.Ordinal);
    string? contextPrefix;
    string? fallbackWriter;
    string ExtraColumn => contextPrefix is null ? "" : ",edit";
    string MergeEdit => contextPrefix is null ? "key=excluded.key" : """
        edit=CASE WHEN dirty.edit IS NULL OR (excluded.edit->>'Sequence')::bigint > (dirty.edit->>'Sequence')::bigint
                  THEN excluded.edit ELSE dirty.edit END
        """;

    /// <summary>Label tagged row changes on the watched physical dependencies of this source.</summary>
    public PostgresPerInputIndex<TResult> CaptureContext<TSource>(string kind) where TSource : class
    {
        if (configured) throw new InvalidOperationException("Capture is frozen.");
        PublicationContext.Validate(kind);
        labels.Add(binding.Source<TSource>().ToString(), kind);
        return this;
    }

    /// <summary>Stage receipts for tagged writes using prefix.traceparent and prefix.source_version.
    /// The latest tagged edit by capture sequence wins per queued input. Untagged changes still refresh
    /// the page. Use (Input, Source.Id) as the outbox key. Upgrade all workers before enabling.</summary>
    public PostgresPerInputIndex<TResult> ObservePublication(string prefix, string defaultWriter,
        Func<NpgsqlTransaction, PublicationReceipt<PublicationContext>, CancellationToken, Task> enqueue)
    {
        PublicationContext.Validate(prefix);
        PublicationContext.Validate(defaultWriter);
        ConfigureObservation<PublicationContext>((_, state, _) => Task.FromResult(state.Captured), enqueue);
        contextPrefix = prefix;
        fallbackWriter = defaultWriter;
        return this;
    }

    async Task InstallContext(NpgsqlTransaction tx, int lookupCount, CancellationToken ct)
    {
        if ((contextPrefix is null) != (labels.Count == 0) ||
            labels.Keys.Any(key => !sources.TryGetValue(key, out var feed) || feed is null))
            throw new InvalidOperationException("CaptureContext requires watched sources and a context observer.");
        await using var policy = new NpgsqlCommand($"""
            ALTER TABLE {schema}.control ADD COLUMN IF NOT EXISTS observation text;
            SELECT observation FROM {schema}.control
            """, tx.Connection, tx);
        var retained = await policy.ExecuteScalarAsync(ct) as string;
        var definition = contextPrefix is null ? null : JsonSerializer.Serialize(new { contextPrefix, fallbackWriter, labels });
        if (retained != null && retained != definition)
            throw new InvalidOperationException("Retained publication context policy differs.");
        if (definition == null || retained != null) return;
        await using var extend = new NpgsqlCommand($"""
            CREATE SEQUENCE {schema}.edit_sequence;
            ALTER TABLE {schema}.dirty ADD COLUMN edit jsonb;
            """, tx.Connection, tx);
        await extend.ExecuteNonQueryAsync(ct);
        // The retained context policy and all queue columns are installed atomically.
        for (var i = 0; i < lookupCount; i++)
        {
            await using var alter = new NpgsqlCommand(
                $"ALTER TABLE {schema}.pending_{i} ADD COLUMN IF NOT EXISTS edit jsonb", tx.Connection, tx);
            await alter.ExecuteNonQueryAsync(ct);
        }
        await using var save = new NpgsqlCommand($"UPDATE {schema}.control SET observation=$1", tx.Connection, tx);
        save.Parameters.AddWithValue(definition);
        await save.ExecuteNonQueryAsync(ct);
    }

    // Only validated simple names enter the SQL. Settings on pooled connections may reset to ''.
    string CaptureEdit(string shape)
    {
        if (!labels.TryGetValue(shape, out var kind)) return "";
        return $$"""
            IF TG_OP <> 'TRUNCATE' THEN
                trace_id := current_setting('{{contextPrefix}}.traceparent', true);
                version_id := nullif(current_setting('{{contextPrefix}}.source_version', true),'');
                IF version_id IS NOT NULL AND trace_id COLLATE "C" ~ '^{{PublicationContext.TraceShape}}$'
                   AND substr(trace_id,4,32) <> repeat('0',32) AND substr(trace_id,37,16) <> repeat('0',16) THEN
                    -- An external writer's telemetry must never invalidate a business change.
                    BEGIN
                        edit_started := nullif(current_setting('{{contextPrefix}}.started_at',true),'')::timestamptz;
                    EXCEPTION WHEN data_exception THEN
                        edit_started := NULL;
                    END;
                    IF NOT isfinite(edit_started) THEN edit_started := NULL; END IF;
                    captured := jsonb_build_object(
                        'Sequence', nextval('{{schema}}.edit_sequence'), 'Id', gen_random_uuid()::text,
                        'StartedAt', coalesce(edit_started,statement_timestamp()),
                        'Context', jsonb_build_object('Kind','{{kind}}','Traceparent',trace_id,'Version',version_id,
                            'Writer',coalesce(nullif(current_setting('{{contextPrefix}}.writer',true),''),'{{fallbackWriter}}')));
                END IF;
            END IF;
            """;
    }
}
