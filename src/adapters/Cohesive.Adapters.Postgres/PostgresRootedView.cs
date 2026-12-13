using System.Text.Json;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Relations.IR;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>PostgreSQL document index for one rooted relation over a table with a unique nonempty text key.
/// Use a dedicated open connection per worker and a stable source partition per view name.</summary>
public sealed class PostgresRootedView<TRoot, TDocument> where TRoot : class where TDocument : class
{
    enum WriteMode { Scan, Replay, Atomic }

    readonly NpgsqlConnection sql;
    readonly Dictionary<string, RelationQueryTraversalInputContract> routes;
    readonly Func<NpgsqlConnection, PostgresRootedView<TRoot, TDocument>> onSession;
    readonly RootedRelation<TDocument> relation;
    readonly RootedPageSources sources;
    readonly Func<NpgsqlDataReader, TRoot> read;
    readonly Func<TDocument, string> documentId;
    readonly long buildLock;
    readonly long writeLock;
    readonly string view;
    readonly string revision;
    readonly string store;
    readonly string table;
    readonly string key;
    readonly int pageSize;
    readonly int maxReplayRounds;
    readonly RootedPageLimits limits;

    /// <summary>Bind the root table and document key. The view name identifies the partition and binding revision.
    /// The compiled plan fingerprint additionally separates changes to relation semantics.</summary>
    public PostgresRootedView(NpgsqlConnection sql, string name, RootedRelation<TDocument> relation,
        RootedPageSources sources, string rootTable, string rootKey, Func<NpgsqlDataReader, TRoot> read,
        Func<TDocument, string> documentId, RootedPageLimits limits, string schema = "public", string? storageSchema = null,
        int maxReplayRounds = 8)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.Roots);
        this.sql = sql ?? throw new ArgumentNullException(nameof(sql));
        this.relation = relation ?? throw new ArgumentNullException(nameof(relation));
        this.sources = sources ?? throw new ArgumentNullException(nameof(sources));
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.documentId = documentId ?? throw new ArgumentNullException(nameof(documentId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReplayRounds);
        this.maxReplayRounds = maxReplayRounds;
        pageSize = limits.Roots;
        this.limits = limits;
        store = Quote(storageSchema ?? schema);
        table = Quote(schema) + "." + Quote(rootTable);
        key = Quote(rootKey);
        routes = CompileRoutes(relation.Plan.InputContract.Traversals);
        onSession = session => new(session, name, relation, sources, rootTable, rootKey, read, documentId,
            limits, schema, storageSchema, maxReplayRounds);
        var plan = RelationQueryCompiledPlanReference.From(relation.Plan);
        view = name;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"cohesive/rooted/{store}/{view}"));
        buildLock = BinaryPrimitives.ReadInt64LittleEndian(hash);
        writeLock = BinaryPrimitives.ReadInt64LittleEndian(hash.AsSpan(8));
        revision = RelationQueryCompiledPlanReferenceFingerprinter.Compute(plan).Value;
    }

    static string Quote(string value) => PostgresSqlDialect.Identifier(value).ToSql(PostgresSqlDialect.Instance);

    /// <summary>Install the versioned store in the selected schema. Unknown or unversioned
    /// tables are never adopted. Initialize once before using a store.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await using var metadata = Command($"""
            create table if not exists {store}.cohesive_root_schema (
                singleton boolean primary key check(singleton), version integer not null);
            lock table {store}.cohesive_root_schema in exclusive mode;
            """);
        await metadata.ExecuteNonQueryAsync(ct);
        await using var check = Command($"select version from {store}.cohesive_root_schema");
        var version = await check.ExecuteScalarAsync(ct);
        if (version is null)
        {
            // Install v1 atomically. Future migrations run under the same lock before advancing the version.
            await using var install = Command($"""
                create table {store}.cohesive_root_generations (
                    id uuid primary key, name text not null, revision text not null, last_root text);
                create unique index cohesive_root_generation_state
                    on {store}.cohesive_root_generations(name, (last_root is null));
                create table {store}.cohesive_root_documents (
                    scope uuid references {store}.cohesive_root_generations on delete cascade,
                    root text collate "C", body jsonb, primary key(scope, root));
                create table {store}.cohesive_root_dependencies (
                    scope uuid, input_id text, lookup text, root text collate "C",
                    primary key(scope, input_id, lookup, root),
                    foreign key(scope, root) references {store}.cohesive_root_documents on delete cascade);
                create index cohesive_root_dependencies_by_root
                    on {store}.cohesive_root_dependencies(scope, root);
                insert into {store}.cohesive_root_schema values (true, 1);
                """);
            await install.ExecuteNonQueryAsync(ct);
        }
        if (version is null or 1)
        {
            // V1 never accepted changes during builds. A stopped V1 writer can resume its cursor.
            await using var upgrade = Command($"""
                create table {store}.cohesive_root_pending (
                    receipt bigint generated always as identity,
                    scope uuid references {store}.cohesive_root_generations on delete cascade,
                    route text, lookup text, primary key(scope, route, lookup), unique(scope, receipt));
                update {store}.cohesive_root_schema set version=2;
                """);
            await upgrade.ExecuteNonQueryAsync(ct);
        }
        else if (version is not 2)
            throw new InvalidOperationException($"Unsupported rooted view schema version {version}.");
        await transaction.CommitAsync(ct);
    }

    /// <summary>Return the unfinished generation identity for this view, including another revision.</summary>
    public async Task<Guid?> PendingBackfillAsync(CancellationToken ct = default)
    {
        await using var command = Command($"select id from {store}.cohesive_root_generations where name=$1 and last_root is not null", view);
        return await command.ExecuteScalarAsync(ct) as Guid?;
    }

    /// <summary>Discard exactly the inspected, idle generation. Returns false if it was replaced or published.
    /// Throws if a worker holds the view lease. The published generation is never removed.</summary>
    public async Task<bool> AbortBackfillAsync(Guid generation, CancellationToken ct = default)
    {
        await using var lease = await PostgresSessionLease.AcquireIsolatedAsync(sql, buildLock, ct);
        return await onSession(lease.Connection).Discard(generation, ct);
    }

    async Task<bool> Discard(Guid generation, CancellationToken ct)
    {
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await Gate(ct);
        await using var discard = Command($"""
            delete from {store}.cohesive_root_generations where name=$1 and id=$2 and last_root is not null
            """, view, generation);
        var deleted = await discard.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return deleted == 1;
    }

    // One live change holds this gate across all reads and writes to keep its documents and
    // replay keys atomic. Build registration, cutover and abort wait behind it. Scan and
    // optimistic replay read outside the gate. The final drain runs inside it to guarantee progress.
    async Task Gate(CancellationToken ct)
    {
        await using var gate = Command("select pg_advisory_xact_lock($1)", writeLock);
        await gate.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Build or resume under one session lease. Replay delivered changes before atomic cutover.
    /// The count includes scanned roots only. Concurrent workers must use separate connections.
    /// After the configured optimistic rounds, remaining work runs under the write lock.</summary>
    public async Task<long> BackfillAsync(CancellationToken ct = default)
    {
        await using var lease = await PostgresSessionLease.AcquireIsolatedAsync(sql, buildLock, ct);
        return await onSession(lease.Connection).Build(ct);
    }

    async Task<long> Build(CancellationToken ct)
    {
        var (generation, cursor) = await BeginBuild(ct);
        var count = await Refresh(generation, cursor, null, [], WriteMode.Scan, ct);
        for (var round = 0; round < maxReplayRounds; round++)
        {
            await ReplayRound(generation, WriteMode.Replay, ct);
            if (await TryPublish(generation, drain: round == maxReplayRounds - 1, ct))
                return count;
        }
        throw new InvalidOperationException("Final cutover did not publish.");
    }

    async Task<(Guid Id, string Cursor)> BeginBuild(CancellationToken ct)
    {
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await Gate(ct);
        await using var begin = Command($"""
            insert into {store}.cohesive_root_generations as g values ($1,$2,$3,'')
            on conflict (name, (last_root is null)) do update set name=g.name
            where g.revision=excluded.revision returning id,last_root
            """, Guid.NewGuid(), view, revision);
        (Guid, string) build;
        await using (var reader = await begin.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("Another revision has an unfinished build. Inspect PendingBackfillAsync before calling AbortBackfillAsync.");
            build = (reader.GetGuid(0), reader.GetString(1));
        }
        await transaction.CommitAsync(ct);
        return build;
    }

    async Task<bool> TryPublish(Guid generation, bool drain, CancellationToken ct)
    {
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await Gate(ct);
        await using var pending = Command($"select 1 from {store}.cohesive_root_pending where scope=$1 limit 1", generation);
        if (await pending.ExecuteScalarAsync(ct) != null)
        {
            if (!drain)
                return false;
            // Apply takes this same gate before recording receipts. The tail is now finite,
            // and its acknowledgements roll back with publication if a provider fails.
            await ReplayRound(generation, WriteMode.Atomic, ct);
            if (await pending.ExecuteScalarAsync(ct) != null)
                throw new InvalidOperationException("Unexpected pending work under the publication lock.");
        }
        await using var retire = Command($"delete from {store}.cohesive_root_generations where name=$1 and last_root is null", view);
        await retire.ExecuteNonQueryAsync(ct);
        await using var publish = Command($"update {store}.cohesive_root_generations set last_root=null where id=$1 and last_root is not null", generation);
        if (await publish.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Build generation disappeared before publication.");
        await transaction.CommitAsync(ct);
        return true;
    }

    internal static Dictionary<string, RelationQueryTraversalInputContract> CompileRoutes(
        IEnumerable<RelationQueryTraversalInputContract> traversals)
    {
        var result = new Dictionary<string, RelationQueryTraversalInputContract>(StringComparer.Ordinal);
        foreach (var edge in traversals)
        {
            var route = Route(edge);
            if (!result.TryAdd(route, edge))
                throw new ArgumentException($"Ambiguous replay route for {edge.ResultShape}: inputs " +
                    $"'{result[route].Input.Id.Value}' and '{edge.Input.Id.Value}'.", nameof(traversals));
        }
        return result;
    }

    // Input IDs belong to a plan. Carry the logical lookup across revisions and resolve the
    // new plan's input ID at replay. No CLR names or change payloads enter the store.
    static string Route(RelationQueryTraversalInputContract edge) =>
        JsonSerializer.Serialize(new[] { edge.ResultShape.GraphId.Value, edge.ResultShape.ShapeId.Value,
            edge.Input.Direction == RelationshipTraversalDirection.Inverse ? edge.Definition.SourceReference.ToString() : null });

    /// <summary>Atomically refresh the published view and record lookup invalidations for any private build.
    /// Deliver changes through the published revision after source commit. Retry failures before acknowledging.
    /// One change per view can run at a time, including provider reads and all affected pages.</summary>
    public async Task<long> ApplyAsync<T>(T? before, T? after, CancellationToken ct = default) where T : class
    {
        var keys = relation.ChangeKeys(before, after);
        RelationQueryTraversalInputContract? edge = null;
        if (typeof(T) != typeof(TRoot))
        {
            var input = relation.TraversalInput<T>();
            edge = relation.Plan.InputContract.Traversals.Single(t => t.Input.Id == input);
        }
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await Gate(ct);
        await using var current = Command($"""
            select id from {store}.cohesive_root_generations where name=$1 and revision=$2 and last_root is null
            """, view, revision);
        if (await current.ExecuteScalarAsync(ct) is not Guid generation)
            throw new InvalidOperationException("Apply changes through the currently published revision.");
        await using var log = Command($"""
            insert into {store}.cohesive_root_pending(scope, route, lookup)
            select id, $2, k from {store}.cohesive_root_generations cross join unnest($3::text[]) keys(k)
            where name=$1 and last_root is not null
            on conflict(scope, route, lookup) do update set receipt=default
            """, view, edge == null ? "" : Route(edge), keys);
        await log.ExecuteNonQueryAsync(ct);
        long count;
        if (edge is null)
        {
            foreach (var chunk in keys.Chunk(pageSize))
                await Replace(generation, [.. chunk], WriteMode.Atomic, ct);
            count = keys.Length;
        }
        else
            count = await Refresh(generation, "", edge.Input.Id.Value, keys, WriteMode.Atomic, ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    async Task ReplayRound(Guid generation, WriteMode mode, CancellationToken ct)
    {
        // Every new or repeated invalidation gets a later receipt. Never chase those in this round.
        await using var high = Command($"select max(receipt) from {store}.cohesive_root_pending where scope=$1", generation);
        if (await high.ExecuteScalarAsync(ct) is not long through)
            return;

        // An owner key from a changed relationship may have no meaning in the new plan.
        // One scan covers all such invalidations. Root changes still need individual replay
        // because a scan of current rows cannot remove a deleted root.
        string[] known = ["", .. routes.Keys];
        var unmatched = $"from {store}.cohesive_root_pending where scope=$1 and receipt <= $2 and route <> all($3)";
        await using var check = Command($"select 1 {unmatched} limit 1", generation, through, known);
        if (await check.ExecuteScalarAsync(ct) != null)
        {
            await Refresh(generation, "", null, [], mode, ct);
            await using var clear = Command($"delete {unmatched}", generation, through, known);
            await clear.ExecuteNonQueryAsync(ct);
        }
        while (await ReplayOne(generation, through, mode, ct))
            ct.ThrowIfCancellationRequested();
    }

    async Task<bool> ReplayOne(Guid generation, long through, WriteMode mode, CancellationToken ct)
    {
        await using var next = Command($"""
            select receipt, route, lookup from {store}.cohesive_root_pending
            where scope=$1 and receipt <= $2 order by receipt limit 1
            """, generation, through);
        long receipt;
        string route, lookup;
        await using (var reader = await next.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return false;
            receipt = reader.GetInt64(0);
            route = reader.GetString(1);
            lookup = reader.GetString(2);
        }
        if (route.Length == 0)
            await Replace(generation, [lookup], mode, ct);
        else
        {
            var edge = routes[route];
            await Refresh(generation, "", edge.Input.Id.Value, [lookup], mode, ct);
        }
        // A concurrent update to the same key gets a fresh receipt. Leave it for another pass.
        await using var ack = Command($"delete from {store}.cohesive_root_pending where scope=$1 and receipt=$2", generation, receipt);
        await ack.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>Read a published document. Throws for an unpublished revision. Null means absent or filtered.</summary>
    public async Task<TDocument?> GetAsync(string root, CancellationToken ct = default)
    {
        await using var command = Command($"""
            select d.body::text from {store}.cohesive_root_generations g
            left join {store}.cohesive_root_documents d on d.scope=g.id and d.root=$3
            where g.name=$1 and g.revision=$2 and g.last_root is null
            """, view, revision, root);
        return await command.ExecuteScalarAsync(ct) switch
        {
            null => throw new InvalidOperationException("No published generation for this view revision."),
            DBNull => null,
            string body => JsonSerializer.Deserialize<TDocument>(body),
            _ => throw new InvalidOperationException("Unexpected stored document.")
        };
    }

    async Task<long> Refresh(Guid generation, string cursor, string? input, string[] keys, WriteMode mode, CancellationToken ct)
    {
        long count = 0;
        while (true)
        {
            var ids = await Next(generation, input, keys, cursor, ct);
            if (ids.Count == 0)
                return count;
            await Replace(generation, ids, mode, ct);
            cursor = ids[^1];
            count += ids.Count;
        }
    }

    async Task<List<string>> Next(Guid generation, string? input, string[] keys, string cursor, CancellationToken ct)
    {
        await using var page = input is null
            ? Command($"""
                select {key} collate "C" from {table} where {key} collate "C" > $1 order by 1 limit $2
                """, cursor, pageSize)
            : Command($"""
                select distinct d.root from unnest($4::text[]) k(lookup)
                cross join lateral (
                    select root from {store}.cohesive_root_dependencies
                    where scope=$1 and input_id=$5 and lookup=k.lookup and root > $2 order by root limit $3
                ) d order by d.root limit $3
                """, generation, cursor, pageSize, keys, input);
        List<string> result = [];
        await using var reader = await page.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetString(0));
        return result;
    }

    async Task Replace(Guid generation, List<string> ids, WriteMode mode, CancellationToken ct)
    {
        var roots = new List<TRoot>();
        var requested = ids.ToHashSet(StringComparer.Ordinal);
        await using (var query = Command($"select * from {table} where {key} = any($1) limit $2", ids.ToArray(), (long)ids.Count + 1))
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                roots.Add(read(reader));
        }
        var page = await relation.ReadPageAsync(roots, sources, limits, ct);
        var present = page.RootIds.ToHashSet(StringComparer.Ordinal);
        if (!present.IsSubsetOf(requested))
            throw new InvalidOperationException("Root reader returned unrelated identities.");
        var bodies = page.Rows.ToDictionary(documentId);
        if (bodies.Keys.Any(id => !present.Contains(id)))
            throw new InvalidOperationException("A document identity must be its root key.");

        // Live changes and the final drain own their transaction. Other passes commit per page.
        await using var transaction = mode == WriteMode.Atomic ? null : await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await using var remove = Command($"delete from {store}.cohesive_root_documents where scope=$1 and root=any($2)", generation, ids.ToArray());
        await remove.ExecuteNonQueryAsync(ct);
        await using var write = Command($"""
            insert into {store}.cohesive_root_documents
            select $1, root, body from jsonb_to_recordset($2::jsonb) d(root text, body jsonb)
            """, generation, JsonSerializer.Serialize(present.Select(root => new { root, body = bodies.GetValueOrDefault(root) })));
        await write.ExecuteNonQueryAsync(ct);
        await using var index = Command($"""
            insert into {store}.cohesive_root_dependencies
            select $1, input_id, lookup, root from jsonb_to_recordset($2::jsonb) d(input_id text, lookup text, root text)
            """, generation, JsonSerializer.Serialize(page.Dependencies.Select(d =>
                new { input_id = d.Input.Value, lookup = d.Key, root = d.Root })));
        await index.ExecuteNonQueryAsync(ct);
        if (mode == WriteMode.Scan)
        {
            await using var advance = Command($"""
                update {store}.cohesive_root_generations set last_root=$2 where id=$1 and last_root is not null
                """, generation, ids[^1]);
            if (await advance.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Cannot checkpoint an inactive build.");
        }
        if (transaction != null)
            await transaction.CommitAsync(ct);
    }

    NpgsqlCommand Command(string text, params object[] values)
    {
        var command = new NpgsqlCommand(text, sql);
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
        return command;
    }
}
