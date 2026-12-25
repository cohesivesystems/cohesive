using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Control;
using Cohesive.Storage.Materialization;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Committed operating point and acknowledged baseline progress.</summary>
public sealed record PerInputIndexStatus(int Active, int? Building, long Completed, int PagesPerSecond);

/// <summary>Hosts a per-input publication with a PostgreSQL transactional change feed and a generation-aware target.
/// Configure each source as watched or fixed for this workload. Capture supports direct keys, inferred fixed joins and explicit mutable lookups.</summary>
public sealed partial class PostgresPerInputIndex<TResult> : BackgroundService
{
    readonly NpgsqlDataSource db;
    readonly PerInputIndexBinding<string, TResult> binding;
    sealed record Parent(string Shape, string Table, string Id, string Page);
    sealed record Feed(string Table, string Column, Parent? Lookup = null);
    readonly SortedDictionary<string, Feed?> sources = new(StringComparer.Ordinal);
    readonly string schema;
    readonly long lease;
    readonly TimeSpan idleInterval;
    readonly MaterializationIndexSyncAdmissionGate admission;
    readonly MaterializationIndexSyncAdmissionResource resource;
    readonly MaterializationIndexSyncAdmissionLimits limits;
    bool initialized;
    bool OnDemand => retryWhen != null;
    Func<Exception, bool>? retryWhen;
    TimeSpan retryDelay;
    bool configured;
    bool includeReplicatedWrites;

    /// <summary>Bind the database, definition and target. A shared gate can reserve target capacity across indexes.</summary>
    public PostgresPerInputIndex(NpgsqlDataSource database, PerInputIndexBinding<string, TResult> binding,
        TimeSpan? idleInterval = null, MaterializationIndexSyncAdmissionGate? admission = null,
        MaterializationIndexSyncAdmissionLimits? limits = null, string? targetResource = null)
    {
        db = database ?? throw new ArgumentNullException(nameof(database));
        this.binding = binding ?? throw new ArgumentNullException(nameof(binding));
        this.admission = admission ?? new();
        this.limits = limits ?? new(totalMaximum: 2, realtimeMaximum: 2, rebuildMaximum: 1, realtimeReservation: 1);
        resource = new(ControlStageKind.Target, targetResource ?? binding.Target.Id.Value);
        this.idleInterval = idleInterval ?? TimeSpan.FromMilliseconds(10);
        if (this.idleInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleInterval));
        // One exclusive namespace per physical target in this database. Definition drift is checked inside it.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(binding.Target.Id.Value));
        schema = PostgresPublicationInspection.Schema(hash);
        lease = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(hash);
    }

    /// <summary>Install capture at startup but leave first publication to RequestPublicationAsync.
    /// Reads must use the source until StatusAsync reports a nonzero Active generation.
    /// The hosted loop retries only failures explicitly classified as transient by the caller.</summary>
    public PostgresPerInputIndex<TResult> PublishOnDemand(Func<Exception, bool> retryWhen, TimeSpan? retryDelay = null)
    {
        if (configured) throw new InvalidOperationException("Configure publication before initialization.");
        ArgumentNullException.ThrowIfNull(retryWhen);
        var delay = retryDelay ?? TimeSpan.FromSeconds(1);
        if (delay <= TimeSpan.Zero || delay.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(retryDelay));
        this.retryWhen = retryWhen;
        this.retryDelay = delay;
        return this;
    }

    /// <summary>Enroll this publication's row and truncate triggers for both ordinary and logical
    /// replication apply sessions on every watched table. Enrollment persists on the database;
    /// omitting this option on reattach preserves existing trigger settings.</summary>
    public PostgresPerInputIndex<TResult> IncludeReplicatedWrites()
    {
        if (configured) throw new InvalidOperationException("Configure replication capture before initialization.");
        includeReplicatedWrites = true;
        return this;
    }

    /// <summary>Capture the declared direct key from both physical row images in the writer's transaction.</summary>
    public PostgresPerInputIndex<TResult> Watch<TSource>(SqlQualifiedTable table, string? keyColumn = null) where TSource : class
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.SchemaName is null) throw new ArgumentException("Use a schema-qualified source table.", nameof(table));
        var member = binding.DirectKey<TSource>();
        string column = keyColumn ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(member);
        var dialect = PostgresSqlDialect.Instance;
        var physical = table.ToSql(dialect);
        Register<TSource>(new(physical, QuoteColumn(column)));
        directColumns.Add(binding.Source<TSource>().ToString(), column);
        return this;
    }

    /// <summary>Capture both images through an immutable parent relation. Column overrides name physical
    /// columns only; the query determines the join and routing fields. The lookup may return multiple keys.</summary>
    public PostgresPerInputIndex<TResult> WatchThrough<TSource, TParent>(SqlQualifiedTable table,
        SqlQualifiedTable parent, string? foreignKeyColumn = null, string? parentKeyColumn = null,
        string? pageKeyColumn = null) where TSource : class where TParent : class
    {
        if (table?.SchemaName is null || parent?.SchemaName is null)
            throw new ArgumentException("Use schema-qualified source and parent relations.");
        var join = binding.JoinKey<TSource, TParent>();
        var dialect = PostgresSqlDialect.Instance;
        string Column(string? physical, string member) =>
            new SqlQualifiedTable(physical ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(member)).ToSql(dialect);
        Register<TSource>(new(table.ToSql(dialect), Column(foreignKeyColumn, join.ForeignKey),
            new(binding.Source<TParent>().ToString(), parent.ToSql(dialect), Column(parentKeyColumn, join.ParentKey),
                Column(pageKeyColumn, join.PageKey))));
        return this;
    }

    /// <summary>Declare a relation source invariant for the entire indexed workload.</summary>
    public PostgresPerInputIndex<TResult> Fixed<TSource>() where TSource : class
    {
        Register<TSource>(null);
        return this;
    }

    void Register<TSource>(Feed? feed) where TSource : class
    {
        if (configured) throw new InvalidOperationException("The running publication's source bindings are frozen.");
        if (feed != null && Registered(feed.Table))
            throw new ArgumentException("Each physical change table must be bound once.");
        if (!sources.TryAdd(binding.Source<TSource>().ToString(), feed))
            throw new ArgumentException($"Duplicate source policy for {typeof(TSource)}.");
    }

    static MaterializationGenerationId Generation(int ordinal) =>
        new("g" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Install capture before the initial scan. By default startup waits for a complete baseline and successful cutover.
    /// A restart attaches to its retained state. Only this publication may own the target namespace.</summary>
    public override async Task StartAsync(CancellationToken ct)
    {
        await InitializeAsync(ct);
        await base.StartAsync(ct);
    }

    /// <summary>Idempotently install capture, validate retained configuration and finish first publication unless on demand.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (sources.Count != binding.SourceCount || (mapped.Count == 0 && sources.Values.All(s => s is null)))
            throw new InvalidOperationException("Bind every query source as watched or fixed, with at least one watched source.");
        configured = true;
        await using (var conn = await db.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await using var admission = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", conn, tx);
            admission.Parameters.AddWithValue(lease);
            await admission.ExecuteNonQueryAsync(ct);
            var definitions = mapped.Count == 0 ? null : await ResolveMapped(tx, ct);
            foreach (var source in sources.Values)
                if (source?.Lookup is { } parent && sources[parent.Shape] != null)
                    throw new InvalidOperationException("A joined capture requires a fixed lookup parent.");
            var config = JsonSerializer.Serialize(new { id = binding.Id.Value, binding.Fingerprint,
                sources = sources.Select(x => new { shape = x.Key, table = x.Value?.Table, column = x.Value?.Column }) });
            if (sources.Values.Any(s => s?.Lookup != null))
                config = JsonSerializer.Serialize(new { directConfiguration = config, joinedSources = sources.Values.Where(s => s?.Lookup != null) });
            if (mutable.Count != 0)
                config = JsonSerializer.Serialize(new { definition = config, mutable });
            if (OnDemand)
                config = JsonSerializer.Serialize(new { definition = config, onDemand = true });
            if (definitions != null)
                config = JsonSerializer.Serialize(new { definition = config, mapped, definitions });
            await using var ddl = new NpgsqlCommand($"""
                CREATE SCHEMA IF NOT EXISTS {schema};
                CREATE TABLE IF NOT EXISTS {schema}.control (
                    singleton boolean PRIMARY KEY CHECK(singleton), config text NOT NULL, active integer NOT NULL,
                    building integer, completed bigint NOT NULL, rate integer NOT NULL, due timestamptz NOT NULL,
                    promoting boolean NOT NULL DEFAULT false);
                ALTER TABLE {schema}.control ADD COLUMN IF NOT EXISTS preparing boolean NOT NULL DEFAULT false;
                CREATE TABLE IF NOT EXISTS {schema}.baseline (key text COLLATE "C" PRIMARY KEY);
                CREATE TABLE IF NOT EXISTS {schema}.dirty (key text COLLATE "C" PRIMARY KEY, queued timestamptz NOT NULL);
                """, conn, tx);
            await ddl.ExecuteNonQueryAsync(ct);
            await using var inspect = new NpgsqlCommand($"SELECT config FROM {schema}.control FOR UPDATE", conn, tx);
            var pinned = await inspect.ExecuteScalarAsync(ct) as string;
            if (pinned != null && pinned != config)
                throw new InvalidOperationException("Retained index definition or physical source bindings differ.");
            if (publishObserved is not null)
            {
                await using var extend = new NpgsqlCommand($"""
                    DO $upgrade$
                    BEGIN
                        -- Even ADD COLUMN IF NOT EXISTS needs ACCESS EXCLUSIVE on the trigger queue.
                        IF (SELECT count(*) FROM pg_catalog.pg_attribute
                            WHERE attrelid='{schema}.dirty'::regclass AND NOT attisdropped
                              AND attname IN ('failed_source','failures')) < 2 THEN
                            ALTER TABLE {schema}.dirty ADD COLUMN IF NOT EXISTS failed_source text,
                                ADD COLUMN IF NOT EXISTS failures integer NOT NULL DEFAULT 0;
                        END IF;
                    END $upgrade$;
                    """, conn, tx);
                await extend.ExecuteNonQueryAsync(ct);
            }
            var sequence = 0;
            var lookup = 0;
            foreach (var (shape, feed) in sources)
            {
                if (feed == null) continue;
                if (!mutable.TryGetValue(shape, out var route))
                {
                    await InstallTrigger(conn, tx, shape, feed, sequence++, pinned == null, ct);
                    continue;
                }
                await InstallMutable(conn, tx, route, lookup, pinned == null, ct);
                foreach (var table in route.Tables)
                    await InstallTrigger(conn, tx, shape, feed with { Table = table }, sequence++, pinned == null, ct, lookup);
                lookup++;
            }
            if (pinned == null)
            {
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO {schema}.control(singleton,config,active,building,completed,rate,due)
                    VALUES(true,$1,0,CASE WHEN $2 THEN NULL ELSE 1 END,0,0,'-infinity')
                    """, conn, tx);
                insert.Parameters.AddWithValue(config);
                insert.Parameters.AddWithValue(OnDemand);
                await insert.ExecuteNonQueryAsync(ct);
                if (!OnDemand) await StartGeneration(conn, 1, ct);
            }
            await InstallContext(tx, ct);
            if (contextPrefix != null)
            {
                for (var i = 0; i < lookup; i++)
                {
                    await using var alter = new NpgsqlCommand(
                        $"ALTER TABLE {schema}.pending_{i} ADD COLUMN IF NOT EXISTS edit jsonb", conn, tx);
                    await alter.ExecuteNonQueryAsync(ct);
                }
            }
            await tx.CommitAsync(ct);
        }
        initialized = true;
        if (OnDemand) return;
        while ((await StatusAsync(ct)).Active == 0) await RunOnceAsync(ct);
    }

    async Task InstallTrigger(NpgsqlConnection conn, NpgsqlTransaction tx, string shape, Feed feed, int number, bool createTriggers, CancellationToken ct, int? lookup = null)
    {
        var (table, column, parent) = feed;
        string Keys(string image) => parent == null
            ? $"SELECT {image}.{column} AS page"
            : $"SELECT p.{parent.Page} AS page FROM {parent.Table} p WHERE p.{parent.Id}={image}.{column}";
        var allKeys = parent == null ? $"SELECT {column} AS page FROM {table}"
            : $"SELECT p.{parent.Page} AS page FROM {table} c JOIN {parent.Table} p ON p.{parent.Id}=c.{column}";
        await using var check = new NpgsqlCommand($"{allKeys} LIMIT 0", conn, tx);
        await using (var reader = await check.ExecuteReaderAsync(ct))
            if (reader.GetFieldType(0) != typeof(string)) throw new ArgumentException("A watched index key must be a text column.");
        var extra = contextPrefix == null ? "" : ",captured";
        string Enqueue(string keys) => lookup.HasValue
            ? $"INSERT INTO {schema}.pending_{lookup}(key{ExtraColumn}) SELECT DISTINCT page COLLATE \"C\"{extra} FROM ({keys}) k"
            : $"INSERT INTO {schema}.dirty(key,queued{ExtraColumn}) SELECT DISTINCT page COLLATE \"C\",statement_timestamp(){extra} FROM ({keys}) k "
            + (parent == null ? "" : "WHERE page IS NOT NULL ")
            + $"ORDER BY 1 ON CONFLICT (key) DO UPDATE SET {MergeEdit}";
        var body = $"""
            {(contextPrefix == null ? "" : "DECLARE captured jsonb; trace_id text; version_id text;")}
            BEGIN
                {CaptureEdit(shape)}
                IF TG_OP = 'TRUNCATE' THEN
                    {Enqueue(allKeys)};
                ELSIF TG_OP = 'UPDATE' THEN
                    {Enqueue(Keys("OLD") + " UNION ALL " + Keys("NEW"))};
                ELSIF TG_OP = 'DELETE' THEN
                    {Enqueue(Keys("OLD"))};
                ELSE
                    {Enqueue(Keys("NEW"))};
                END IF;
                RETURN NULL;
            END
            """;
        // Use a quoted SQL literal for the function body even when a quoted identifier contains a dollar delimiter.
        var literal = "E'" + body.Replace("\\", "\\\\").Replace("'", "''") + "'";
        // Refresh the function on reattach without resetting replica-trigger enablement.
        var triggerDdl = createTriggers ? $"""
            CREATE TRIGGER {schema}_capture AFTER INSERT OR UPDATE OR DELETE ON {table}
            FOR EACH ROW EXECUTE FUNCTION {schema}.capture_{number}();
            CREATE TRIGGER {schema}_truncate BEFORE TRUNCATE ON {table}
            FOR EACH STATEMENT EXECUTE FUNCTION {schema}.capture_{number}();
            """ : "";
        var enrollment = includeReplicatedWrites ? $"""
            ALTER TABLE {table} ENABLE ALWAYS TRIGGER {schema}_capture;
            ALTER TABLE {table} ENABLE ALWAYS TRIGGER {schema}_truncate;
            """ : "";
        await using var cmd = new NpgsqlCommand($"""
            CREATE OR REPLACE FUNCTION {schema}.capture_{number}() RETURNS trigger LANGUAGE plpgsql AS {literal};
            {triggerDdl}
            {enrollment}
            """, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
        if (mutable.Count != 0)
            await VerifyCapture(conn, tx, table, number, ct);
    }

    async Task StartGeneration(NpgsqlConnection conn, int generation, CancellationToken ct)
    {
        await binding.Target.EnsureGenerationAsync(Generation(generation), ct);
        await using var copy = await conn.BeginBinaryImportAsync($"COPY {schema}.baseline(key) FROM STDIN (FORMAT BINARY)", ct);
        await foreach (var input in binding.Inputs(ct).WithCancellation(ct))
        {
            await copy.StartRowAsync(ct);
            await copy.WriteAsync(input, NpgsqlTypes.NpgsqlDbType.Text, ct);
        }
        await copy.CompleteAsync(ct);
    }

    /// <summary>Durably request the first generation without contacting the target or enumerating inputs.
    /// Repeated calls during or after publication are no-ops. Use BeginAsync for a later rebuild.</summary>
    public async Task RequestPublicationAsync(CancellationToken ct = default)
    {
        if (!OnDemand || !initialized)
            throw new InvalidOperationException("Initialize the index with PublishOnDemand before requesting publication.");
        await using var cmd = db.CreateCommand($"""
            UPDATE {schema}.control SET building=1, preparing=true WHERE active=0 AND building IS NULL
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Begin a new isolated generation at the specified rate; returns false when a rebuild is in progress.</summary>
    public async Task<bool> BeginAsync(int pagesPerSecond, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pagesPerSecond);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand($"""
            UPDATE {schema}.control SET building=active+1,completed=0,rate=$1,due='-infinity'
            WHERE active>0 AND building IS NULL RETURNING building
            """, conn, tx);
        command.Parameters.AddWithValue(pagesPerSecond);
        if (await command.ExecuteScalarAsync(ct) is not int generation) return false;
        await StartGeneration(conn, generation, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Zero pauses baseline admissions; foreground work continues. Acknowledgment waits for in-flight work.</summary>
    public async Task<bool> SetRateAsync(int pagesPerSecond, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pagesPerSecond);
        await using var cmd = db.CreateCommand($"UPDATE {schema}.control SET rate=$1,due='-infinity' WHERE active>0 AND building IS NOT NULL AND NOT promoting");
        cmd.Parameters.AddWithValue(pagesPerSecond);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Read the last committed operating point and baseline checkpoint.</summary>
    public async Task<PerInputIndexStatus> StatusAsync(CancellationToken ct = default)
    {
        await using var cmd = db.CreateCommand($"SELECT active,building,completed,rate FROM {schema}.control");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Index has not been initialized.");
        return new(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.GetInt64(2), r.GetInt32(3));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await RunOnceAsync(ct)) await Task.Delay(idleInterval, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && retryWhen?.Invoke(error) == true)
            {
                // The failed step retained its work. Retry against the same durable generation.
                await Task.Delay(retryDelay, ct);
            }
        }
    }

    /// <summary>Apply a bounded scheduling step. Serialize all target writes with the same durable control row.
    /// A failed external call rolls back its claimed keys; an acknowledged replacement can safely replay.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var step = await RunStepAsync(conn, baselineOnly: false, ct);
        // A busy live queue must still give the rebuild its turn. Recheck the generation,
        // rate and pause state under the control lock after committing the receipt.
        if (step.BaselineDue)
            await RunStepAsync(conn, baselineOnly: true, ct);
        return step.Worked;
    }

    async Task<(bool Worked, bool BaselineDue)> RunStepAsync(NpgsqlConnection conn, bool baselineOnly, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var state = new NpgsqlCommand($"SELECT active,building,active=0 OR (rate>0 AND due<=clock_timestamp()),promoting,preparing FROM {schema}.control FOR UPDATE", conn, tx);
        int active;
        int? building;
        bool due, promoting, preparing;
        await using (var r = await state.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Index has not been initialized.");
            active = r.GetInt32(0);
            building = r.IsDBNull(1) ? null : r.GetInt32(1);
            due = r.GetBoolean(2);
            promoting = r.GetBoolean(3);
            preparing = r.GetBoolean(4);
        }
        if (active == 0 && building is null) return default;
        if (baselineOnly && (preparing || !due || building is null)) return default;
        if (preparing)
        {
            await StartGeneration(conn, building ?? throw new InvalidOperationException("Missing generation to prepare."), ct);
            await Execute($"UPDATE {schema}.control SET preparing=false");
            await tx.CommitAsync(ct);
            return (true, false);
        }

        // Lock a dirty row before reading the source. Concurrent writers must re-enqueue after deletion.
        // The trigger upsert also takes a row lock, so a writer cannot slip an uncommitted change past the claim.
        var resolved = !baselineOnly && mutable.Count > 0 && await ResolveMutable(conn, tx, ct);
        var observe = !baselineOnly && active != 0 ? publishObserved : null;
        var observed = observe is null ? null : await LockObserved(tx, ct);
        var live = baselineOnly ? null : observe is null ? await Claim("dirty", "queued,key") : observed?.Key;
        if (live is not null)
        {
            using var permit = await admission.AcquireAsync(resource, MaterializationIndexSyncWorkloadKind.Realtime, limits, ct);
            if (observe is not null)
                await observe(tx, observed!, Generation(active), building, ct);
            else
            {
                var result = await binding.Reader.ReadAsync(live, ct);
                if (active != 0) await binding.Target.ReplaceAsync(Generation(active), live, result, ct);
                if (building.HasValue) await binding.Target.ReplaceAsync(Generation(building.Value), live, result, ct);
            }
        }
        if (observe is not null && live is not null)
        {
            await tx.CommitAsync(ct);
            return (true, building.HasValue && due);
        }
        var worked = resolved || live is not null;
        if (building is int next && due)
        {
            if (await Claim("baseline", "key") is string key)
            {
                using var permit = await admission.AcquireAsync(resource, MaterializationIndexSyncWorkloadKind.Rebuild, limits, ct);
                var result = await binding.Reader.ReadAsync(key, ct);
                await binding.Target.ReplaceAsync(Generation(next), key, result, ct);
                await Execute($"UPDATE {schema}.control SET completed=completed+1,due=clock_timestamp()+interval '1 second'/greatest(rate,1)");
            }
            else if (!worked && !baselineOnly)
            {
                // Prevent source commits between the final queue check and alias exchange. One lock order for all publications.
                var tables = WatchedTables();
                await Execute($"LOCK TABLE {string.Join(",", tables)} IN SHARE MODE");
                var lookups = string.Concat(Enumerable.Range(0, mutable.Count)
                    .Select(i => $" OR EXISTS(SELECT FROM {schema}.pending_{i})"));
                await using var pending = new NpgsqlCommand($"SELECT EXISTS(SELECT FROM {schema}.dirty){lookups}", conn, tx);
                if (await pending.ExecuteScalarAsync(ct) is false)
                {
                    if (!promoting)
                    {
                        // Persist intent first. Once external cutover can occur, pause must not acknowledge.
                        await Execute($"UPDATE {schema}.control SET promoting=true");
                    }
                    else
                    {
                        await binding.Target.PromoteAsync(active == 0 ? null : Generation(active), Generation(next), ct);
                        await Execute($"UPDATE {schema}.control SET active=building,building=NULL,rate=0,promoting=false");
                    }
                }
            }
            worked = true;
        }
        await tx.CommitAsync(ct);
        return (worked, false);

        async Task<string?> Claim(string table, string order)
        {
            await using var cmd = new NpgsqlCommand($"""
                DELETE FROM {schema}.{table} WHERE key=(SELECT key FROM {schema}.{table} ORDER BY {order}
                    LIMIT 1 FOR UPDATE) RETURNING key
                """, conn, tx);
            return await cmd.ExecuteScalarAsync(ct) as string;
        }

        async Task Execute(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
