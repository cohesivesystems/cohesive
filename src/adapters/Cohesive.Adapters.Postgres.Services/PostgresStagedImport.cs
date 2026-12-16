using Cohesive.Api.Execution.Services;
using Cohesive.Adapters.Sql;
using Cohesive.Execution;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Storage;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Hosts one ordered PostgreSQL source. All durable progress belongs to the application command.</summary>
/// <typeparam name="T">Command input created from one staged row.</typeparam>
/// <remarks>Use one worker per dedicated source and job table. The caller authorizes control requests.
/// Source rows are immutable and complete before admission. Failed attempts stop the worker. A fresh host
/// reselects from committed progress, including when the previous commit response was lost.</remarks>
public sealed class PostgresStagedImport<T> : BackgroundService, IStagedImport<T> where T : class, IStagedRow
{
    readonly NpgsqlDataSource db;
    readonly string jobs;
    readonly string source;
    readonly string tenant;
    readonly Func<StagedPosition, NpgsqlDataReader, T> read;
    readonly PreparedAtomicProcess<T, bool> command;
    const string Columns = "batch_id,state,imported,total,rate";

    readonly StagedSource<T>? mapping;

    /// <summary>Bind a positional record by snake_case column name and inject its StagedPosition.</summary>
    /// <param name="storage">Application registration including StagedImportCursor.Map.</param>
    /// <param name="model">First try Advance with the original position. On rejection return false without writes.</param>
    /// <param name="scope">Trusted authority and partition of all writes.</param>
    /// <param name="authorize">Resource grant checked inside each execution.</param>
    /// <param name="timeout">Budget per command, defaulting to five seconds.</param>
    /// <param name="source">Schema-qualified source with unique (batch_id text, ordinal integer) keys.</param>
    /// <param name="maximumRate">Maximum admitted rows per second.</param>
    /// <exception cref="ArgumentException">Missing cursor dependency, unqualified source or invalid configuration.</exception>
    public PostgresStagedImport(PostgresPersistenceRegistration storage, ProcessModel<T, bool> model,
        InteractionAuthorityScope scope, Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize,
        SqlQualifiedTable source, int maximumRate, TimeSpan? timeout = null)
        : this(storage, model, scope, authorize, timeout ?? TimeSpan.FromSeconds(5), source,
            new StagedSource<T>(), maximumRate) { }

    PostgresStagedImport(PostgresPersistenceRegistration storage, ProcessModel<T, bool> model,
        InteractionAuthorityScope scope, Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize,
        TimeSpan timeout, SqlQualifiedTable source, StagedSource<T> mapping, int maximumRate)
        : this(storage, model, scope, authorize, timeout, source, mapping.Read, maximumRate) =>
        this.mapping = mapping;

    /// <summary>Prepare the command and bind its existing cursor mapping.</summary>
    /// <param name="storage">Application registration including StagedImportCursor.Map.</param>
    /// <param name="model">First try Advance with the original position. On rejection return false without writes.</param>
    /// <param name="scope">Trusted authority and partition of all writes.</param>
    /// <param name="authorize">Resource grant checked inside each execution.</param>
    /// <param name="timeout">Budget per application command.</param>
    /// <param name="source">Schema-qualified source with unique (batch_id text, ordinal integer) keys.</param>
    /// <param name="read">Read application fields by name and preserve the position. Do not retain the reader.</param>
    /// <param name="maximumRate">Maximum admitted rows per second.</param>
    /// <exception cref="ArgumentException">Missing cursor dependency, unqualified source or invalid configuration.</exception>
    public PostgresStagedImport(PostgresPersistenceRegistration storage, ProcessModel<T, bool> model,
        InteractionAuthorityScope scope, Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize,
        TimeSpan timeout, SqlQualifiedTable source, Func<StagedPosition, NpgsqlDataReader, T> read, int maximumRate)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRate);
        if (source?.SchemaName is null)
            throw new ArgumentException("A schema-qualified staged source is required.", nameof(source));
        var advance = ProcessDependency.Transition(StagedImportCursor.Advance);
        if (!model.Dependencies.Any(d => d.HasSameAuthority(advance)))
            throw new ArgumentException("The atomic command must use StagedImportCursor.Advance.", nameof(model));
        command = storage.PrepareAtomic(model, scope, authorize, timeout);
        db = storage.Runtime.DataSource;
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Tenant);
        tenant = scope.Tenant;
        jobs = storage.Bindings.Mapping(StagedImportCursor.Jobs).Table.ToSql(PostgresSqlDialect.Instance);
        this.source = source.ToSql(PostgresSqlDialect.Instance);
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        MaximumRate = maximumRate;
    }

    /// <summary>Maximum accepted rate for this host.</summary>
    public int MaximumRate { get; }

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await command.ValidateCreateMappingsAsync(cancellationToken);
        await using var setup = db.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {jobs} (
                batch_id text PRIMARY KEY, state text NOT NULL CHECK(state IN ('Running','Paused','Completed')),
                imported int NOT NULL DEFAULT 0, total int NOT NULL, rate int NOT NULL CHECK(rate > 0),
                last_ordinal int NOT NULL DEFAULT 0, tenant text NOT NULL, observation_version bigint NOT NULL DEFAULT 0);
            """);
        await setup.ExecuteNonQueryAsync(cancellationToken);
        await using var columns = db.CreateCommand($"SELECT batch_id,ordinal FROM {source} LIMIT 0");
        await using (var reader = await columns.ExecuteReaderAsync(cancellationToken))
        {
            if (reader.GetFieldType(0) != typeof(string) || reader.GetFieldType(1) != typeof(int))
                throw new InvalidOperationException("Staging requires a text batch_id and an int32 ordinal.");
        }
        if (mapping is not null)
        {
            await using var payload = db.CreateCommand($"SELECT * FROM {source} LIMIT 0");
            await using var reader = await payload.ExecuteReaderAsync(cancellationToken);
            mapping.Validate(reader);
        }
        await base.StartAsync(cancellationToken);
    }

    /// <summary>Read committed job state.</summary>
    /// <param name="batch">Batch identity.</param><param name="ct">Request cancellation.</param>
    /// <returns>Null if the job has not started.</returns>
    public Task<StagedImportStatus?> StatusAsync(string batch, CancellationToken ct = default) =>
        Control($"SELECT {Columns} FROM {jobs} WHERE batch_id=$1 AND tenant=$2", batch, null, ct);

    /// <summary>Admit a complete batch or change its rate without resetting progress or resuming it.</summary>
    /// <param name="batch">Batch identity.</param><param name="rate">Positive rows per second up to MaximumRate.</param>
    /// <param name="ct">Request cancellation.</param><returns>Null if the source batch is absent.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Rate is outside the permitted range.</exception>
    /// <exception cref="InvalidOperationException">The batch has duplicate or null ordinals.</exception>
    public async Task<StagedImportStatus?> StartOrUpdateAsync(string batch, int rate, CancellationToken ct = default)
    {
        if (rate < 1 || rate > MaximumRate) throw new ArgumentOutOfRangeException(nameof(rate));
        ArgumentException.ThrowIfNullOrWhiteSpace(batch);
        // The source contract freezes the complete batch before admission.
        await using var count = db.CreateCommand($"""
            SELECT count(*)::int, count(DISTINCT ordinal)::int FROM {source} WHERE batch_id=$1
            """);
        count.Parameters.AddWithValue(batch);
        int total;
        await using (var reader = await count.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            total = reader.GetInt32(0);
            if (total == 0) return null;
            if (total != reader.GetInt32(1))
                throw new InvalidOperationException("A staged batch requires unique, non-null ordinals.");
        }
        return await Control($"""
            INSERT INTO {jobs} AS j(batch_id,tenant,state,total,rate)
            VALUES ($1,$2,'Running',$4,$3)
            ON CONFLICT(batch_id) DO UPDATE SET rate=excluded.rate WHERE j.tenant=$2
            RETURNING {Columns}
            """, batch, rate, ct, total);
    }

    /// <summary>Serialize pause or resume with the command's locked cursor. Completed is terminal.</summary>
    /// <param name="batch">Batch identity.</param><param name="paused">True to pause, false to resume.</param>
    /// <param name="ct">Request cancellation.</param><returns>Committed progress, or null for an unknown job.</returns>
    public Task<StagedImportStatus?> SetPausedAsync(string batch, bool paused, CancellationToken ct = default) =>
        Control($"""
            UPDATE {jobs} SET state=CASE WHEN state='Completed' THEN state ELSE $3 END
            WHERE batch_id=$1 AND tenant=$2 RETURNING {Columns}
            """, batch, paused ? "Paused" : "Running", ct);

    async Task<StagedImportStatus?> Control(string sql, string batch, object? value, CancellationToken ct, int? total = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batch);
        await using var cmd = db.CreateCommand(sql);
        cmd.Parameters.AddWithValue(batch);
        cmd.Parameters.AddWithValue(tenant);
        if (value is not null) cmd.Parameters.AddWithValue(value);
        if (total.HasValue) cmd.Parameters.AddWithValue(total.Value);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? new(row.GetString(0), row.GetString(1), row.GetInt32(2),
            row.GetInt32(3), row.GetInt32(4)) : null;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        StagedPosition? committed = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var next = await SelectAsync(stoppingToken);
            if (next is null)
            {
                await Task.Delay(50, stoppingToken);
                continue;
            }
            var (input, rate) = next.Value;
            if (committed == input.Position)
                throw new InvalidOperationException("Atomic command reported success without advancing its cursor.");
            var outcome = await command.ExecuteAsync(OperationContext.Create(cancellationToken: stoppingToken), input);
            if (outcome.RequireResult()) committed = input.Position;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(1000d / rate)), stoppingToken);
        }
    }

    async Task<(T Input, int Rate)?> SelectAsync(CancellationToken ct)
    {
        // Release the reader before opening the command transaction. Advance checks the original selection again.
        await using var cmd = db.CreateCommand($"""
            SELECT h.*,j.batch_id,j.imported,j.rate,h.ordinal
            FROM {jobs} j LEFT JOIN LATERAL (
                SELECT * FROM {source} s WHERE s.batch_id=j.batch_id AND (j.imported=0 OR s.ordinal>j.last_ordinal)
                ORDER BY s.ordinal LIMIT 1
            ) h ON true WHERE j.tenant=$1 AND j.state='Running' ORDER BY j.batch_id LIMIT 1
            """);
        cmd.Parameters.AddWithValue(tenant);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        // Source columns come first so name-based payload reads cannot resolve to job metadata.
        int start = row.FieldCount - 4;
        if (row.IsDBNull(start + 3)) throw new InvalidOperationException("The immutable batch ended before its recorded total.");
        var position = new StagedPosition(row.GetString(start), row.GetInt32(start + 1), row.GetInt32(start + 3));
        var rate = row.GetInt32(start + 2);
        if (rate < 1 || rate > MaximumRate)
            throw new InvalidOperationException("Persisted rate is outside the configured range.");
        var input = read(position, row);
        if (input?.Position != position) throw new InvalidOperationException("The staged row changed its selected position.");
        return (input, rate);
    }
}
