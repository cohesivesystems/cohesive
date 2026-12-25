using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;
using Cohesive.Model;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Npgsql;
using NpgsqlTypes;

namespace Cohesive.Adapters.Postgres;

/// <summary>A delivery targeted a different plan. Rebind to PublishedRevision and retry the same
/// change images before acknowledging. The rejected call wrote nothing.</summary>
public sealed class RootedViewRevisionChangedException(string viewName, string requestedRevision, string publishedRevision)
    : InvalidOperationException($"View '{viewName}' changed revision. Rebind to '{publishedRevision}' and retry the change.")
{
    /// <summary>Logical view name.</summary>
    public string ViewName { get; } = viewName;
    /// <summary>Revision on the rejected binding.</summary>
    public string RequestedRevision { get; } = requestedRevision;
    /// <summary>Revision observed after acquiring the write gate.</summary>
    public string PublishedRevision { get; } = publishedRevision;
}

/// <summary>A legacy receipt arrived during cutover. Stop outdated writers and resume this build.</summary>
public sealed class RootedViewLegacyWriterException(string viewName, Guid generation)
    : InvalidOperationException($"View '{viewName}' received an incompatible route. Stop legacy writers and resume build '{generation}'.")
{
    /// <summary>Logical view name.</summary>
    public string ViewName { get; } = viewName;
    /// <summary>Unpublished generation retained for recovery.</summary>
    public Guid Generation { get; } = generation;
}

/// <summary>The operator session could not verify the live backend, database and effective role.</summary>
public sealed class RootedViewOperatorMismatchException : InvalidOperationException
{
    /// <summary>The operator and live session identities differ.</summary>
    public RootedViewOperatorMismatchException()
        : base("The operator session must use the same PostgreSQL instance, database and role as the view.") { }
}

/// <summary>PostgreSQL document index for one rooted relation over a table with a unique nonempty text key.
/// Use a dedicated open connection per worker and a stable source partition per view name.</summary>
public sealed partial class PostgresRootedView<TRoot, TDocument> : IMaterializedView<TDocument> where TRoot : class where TDocument : class
{
    enum WriteMode { FreshScan, Scan, Replay, Atomic }

    /// <summary>Use the schema-wide grouped layout. Defaults to individual dependency rows.</summary>
    public bool GroupDependenciesByRoot { get; init; }

    readonly ImmutableSortedDictionary<string, SourceQuery> sourceQueries =
        ImmutableSortedDictionary<string, SourceQuery>.Empty;

    /// <summary>Traversal input IDs resolved against current source rows instead of published memberships.</summary>
    public IEnumerable<string> SourceLookupInputs => sourceQueries.Keys;

    readonly Func<RelationQueryInputId, bool>? retainDependency;

    readonly bool sourceOnlyStore;
    string Documents => sourceOnlyStore ? "cohesive_root_source_documents" : "cohesive_root_documents";

    internal (ImmutableSortedDictionary<string, SourceQuery> Queries, bool SeparateDocuments) SourceStorage
    {
        init
        {
            sourceQueries = value.Queries;
            sourceOnlyStore = value.SeparateDocuments && !StoresDependencies;
            // A persisted writer must never bind to a generation that omitted its dependency rows.
            if (sourceQueries.Count == 0) return;
            retainDependency = !StoresDependencies ? static _ => false : input => !sourceQueries.ContainsKey(input.Value);
            var profile = sourceOnlyStore ? "cohesive/rooted/source/isolated/v1" : "cohesive/rooted/source/v1";
            revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { Profile = profile, revision, Queries = sourceQueries })));
        }
    }

    bool StoresDependencies => composition != null || sourceQueries.Count == 0 || sourceQueries.Count < routes.Count;

    readonly PostgresRootedTables<TRoot>.PagePlan? composition;
    internal PostgresRootedTables<TRoot>.PagePlan? Composition
    {
        init
        {
            if (value == null) return;
            composition = value;
            var fingerprint = value.Fingerprint;
            revision = IncludePlan(revision);
            DependencyFingerprint = IncludePlan(DependencyFingerprint);

            string IncludePlan(string original) => Convert.ToHexStringLower(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new { Profile = "cohesive/rooted/page/v1", original, fingerprint })));
        }
    }

    readonly NpgsqlConnection sql;
    readonly Dictionary<string, RelationQueryTraversalInputContract> routes;
    readonly Func<NpgsqlConnection, PostgresRootedView<TRoot, TDocument>> onSession;
    readonly RootedRelation<TDocument> relation;
    readonly RootedPageSources sources;

    /// <summary>Whether this view consumes changes to this physical source.</summary>
    public bool HandlesChange<T>() where T : class => typeof(T) == typeof(TRoot) ||
        sources.Readers.ContainsKey(typeof(T)) || composition?.Routes.ContainsKey(typeof(T)) == true;



    readonly Func<NpgsqlDataReader, TRoot> read;
    readonly Func<TDocument, string> documentId;
    readonly long buildLock;
    readonly long writeLock;
    readonly string view;
    readonly string relationRevision;
    readonly string revision;
    /// <summary>Compiled fingerprint used to select a binding after cutover.</summary>
    public string Revision => revision;

    /// <summary>Conservative fingerprint of the view partition, SQL root key, compiled shape
    /// snapshots (including identities), relationship catalog and traversal routes. Output
    /// field selection alone can change without invalidating a retained source position.</summary>
    /// <remarks>Callers must separately verify provider identity, retention and the behavior of
    /// application-supplied readers and key selectors. This does not identify a published revision.</remarks>
    public string DependencyFingerprint { get; private init; }
    readonly NpgsqlDataSource? operatorDataSource;
    readonly string store;
    readonly string table;
    readonly string key;
    readonly string keyColumn;
    readonly int pageSize;
    readonly int maxReplayRounds;
    readonly RootedPageLimits limits;

    /// <summary>Bind the root table and document key. The view name identifies the partition and binding revision.
    /// The compiled plan fingerprint additionally separates changes to relation semantics.
    /// Pass an unpooled operatorDataSource for configured authentication, plugins and connection initialization.
    /// Use the same database and role with session affinity and capacity for a separate lease.</summary>
    public PostgresRootedView(NpgsqlConnection sql, string name, RootedRelation<TDocument> relation,
        RootedPageSources sources, string rootTable, string rootKey, Func<NpgsqlDataReader, TRoot> read,
        Func<TDocument, string> documentId, RootedPageLimits limits, string schema = "public", string? storageSchema = null,
        int maxReplayRounds = 8, NpgsqlDataSource? operatorDataSource = null)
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
        this.operatorDataSource = operatorDataSource;
        if (operatorDataSource is not null)
            PostgresSessionLease.RequireUnpooled(operatorDataSource, nameof(operatorDataSource));
        pageSize = limits.Roots;
        this.limits = limits;
        store = Quote(storageSchema ?? schema);
        table = Quote(schema) + "." + Quote(rootTable);
        key = Quote(rootKey);
        keyColumn = rootKey;
        routes = CompileRoutes(relation.PageTraversals);
        onSession = session => new(session, name, relation, sources, rootTable, rootKey, read, documentId,
            limits, schema, storageSchema, maxReplayRounds)
        {
            GroupDependenciesByRoot = GroupDependenciesByRoot,
            Composition = composition,
            SourceStorage = (sourceQueries, sourceOnlyStore),
            ChangeSource = ChangeSource
        };
        var plan = RelationQueryCompiledPlanReference.From(relation.Plan);
        view = name;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"cohesive/rooted/{store}/{view}"));
        buildLock = BinaryPrimitives.ReadInt64LittleEndian(hash);
        writeLock = BinaryPrimitives.ReadInt64LittleEndian(hash.AsSpan(8));
        relationRevision = RelationQueryCompiledPlanReferenceFingerprinter.Compute(plan).Value;
        revision = relationRevision;
        var inputs = relation.Plan.InputContract;
        DependencyFingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Profile = "cohesive/rooted/dependencies/v1",
            store, view, table, key,
            plan.CompilerProfile,
            plan.ShapeSnapshotsFingerprint,
            plan.RelationshipCatalogFingerprint,
            Roots = inputs.Sources.Select(source => new { source.Shape, source.Binding, source.Role }),
            Routes = inputs.Traversals.Select(edge => new
            {
                edge.From, edge.FromShape, edge.Result, edge.ResultShape,
                edge.Input.Relationship, edge.Input.Direction, edge.Definition.SourceReference,
                edge.JoinKind, edge.Cardinality, edge.Requirement
            })
        })));
    }

    static string Quote(string value) => PostgresSqlDialect.Identifier(value).ToSql(PostgresSqlDialect.Instance);

    /// <summary>Install the versioned store in the selected schema. Unknown or unversioned
    /// tables are never adopted. Initialize once before using a store.</summary>
    public Task InitializeAsync(CancellationToken ct = default) => InitializeStore(false, ct);

    /// <summary>Convert the entire v3 store to grouped dependencies in one transaction.
    /// Stop all writers first. This operation requires the grouped binding and is one-way.
    /// A retry on an already migrated store is safe.</summary>
    public Task MigrateDependenciesByRootAsync(CancellationToken ct = default)
    {
        if (!GroupDependenciesByRoot)
            throw new InvalidOperationException("Migration requires a grouped dependency binding.");
        return InitializeStore(true, ct);
    }

    async Task InitializeStore(bool migrate, CancellationToken ct)
    {
        if (operatorDataSource is not null)
        {
            await using var session = await operatorDataSource.OpenConnectionAsync(ct);
            await PostgresSessionLease.ValidateOperatorAsync(sql, session, ct);
        }
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await using var metadata = Command($"""
            create table if not exists {store}.cohesive_root_schema (
                singleton boolean primary key check(singleton), version integer not null);
            lock table {store}.cohesive_root_schema in exclusive mode;
            """);
        await metadata.ExecuteNonQueryAsync(ct);
        await using var check = Command($"select version from {store}.cohesive_root_schema");
        var version = await check.ExecuteScalarAsync(ct);
        if (migrate && version is not (3 or 4))
            throw new InvalidOperationException("Initialize the existing store at version 3 before migration.");
        if (GroupDependenciesByRoot && version is not (null or 4) && !migrate)
            throw new InvalidOperationException("Stop writers and call MigrateDependenciesByRootAsync on the v3 store.");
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
        if (version is null or 1 or 2)
        {
            await using var upgrade = Command($"""
                alter table {store}.cohesive_root_generations add column lookup_routes jsonb;
                update {store}.cohesive_root_schema set version=3;
                """);
            await upgrade.ExecuteNonQueryAsync(ct);
        }
        else if (version is not 3 && !(version is 4 && GroupDependenciesByRoot))
            throw new InvalidOperationException($"Unsupported rooted view schema version {version}.");
        if (GroupDependenciesByRoot && version is not 4)
            await InstallGroupedDependencies(ct);
        // Keep the dependency FK on the standard table. Fully source-backed generations
        // need only one cascade from the generation, with no per-document child probes.
        if (sourceOnlyStore)
        {
            await using var install = Command($"""
                create table if not exists {store}.cohesive_root_source_documents (
                    scope uuid references {store}.cohesive_root_generations on delete cascade,
                    root text collate "C", body jsonb, primary key(scope, root));
                """);
            await install.ExecuteNonQueryAsync(ct);
        }
        await using var checkpoints = Command($"""
            create table if not exists {store}.cohesive_root_checkpoints (
                name text not null, feed text not null, dependencies text not null,
                domain text not null, revision text not null, checkpoint_id text not null,
                checkpoint text not null, primary key(name, feed))
            """);
        await checkpoints.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    // Prefix the input by its PostgreSQL character count. Neither input IDs nor
    // lookups need a reserved separator. Use exactly this encoding on all paths.
    static string DependencyToken(string input = "input_id", string lookup = "lookup") =>
        $"length({input})::text || ':' || {input} || {lookup}";

    async Task InstallGroupedDependencies(CancellationToken ct)
    {
        // Keep the original table, document FK and grants. Failure at any point,
        // including index creation, rolls back both the rewrite and the version.
        await using var rewrite = Command($"""
            set local row_security = off;
            lock table {store}.cohesive_root_dependencies in access exclusive mode;
            create temporary table grouped_root_keys on commit drop as
                select scope, root, array_agg({DependencyToken()} order by input_id collate "C", lookup collate "C") as keys
                from {store}.cohesive_root_dependencies group by scope, root;
            truncate {store}.cohesive_root_dependencies;
            drop index {store}.cohesive_root_dependencies_by_root;
            alter table {store}.cohesive_root_dependencies
                drop column input_id, drop column lookup, add column keys text[] collate "C" not null;
            alter table {store}.cohesive_root_dependencies add primary key(scope,root);
            insert into {store}.cohesive_root_dependencies(scope,root,keys)
                select scope,root,keys from pg_temp.grouped_root_keys;
            create index cohesive_root_dependencies_by_key on {store}.cohesive_root_dependencies
                using gin(keys) with (fastupdate=off);
            update {store}.cohesive_root_schema set version=4;
            """);
        await rewrite.ExecuteNonQueryAsync(ct);
    }

    async Task<PostgresSessionLease> AcquireOperator(CancellationToken ct)
    {
        // Initialization can happen on another worker. Check the actual session before taking the lease.
        var connection = operatorDataSource is null
            ? await PostgresSessionLease.OpenIsolatedAsync(sql, ct)
            : await operatorDataSource.OpenConnectionAsync(ct);
        try
        {
            await PostgresSessionLease.ValidateOperatorAsync(sql, connection, ct);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        return await PostgresSessionLease.AcquireOwnedAsync(connection, buildLock, ct);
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
        await using var lease = await AcquireOperator(ct);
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
    const string WriteGateSql = "select pg_advisory_xact_lock($1)";

    async Task Gate(CancellationToken ct)
    {
        await using var gate = Command(WriteGateSql, writeLock);
        await gate.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Build or resume under one session lease. Replay delivered changes before atomic cutover.
    /// The count includes scanned roots only. Concurrent workers must use separate connections.
    /// After the configured optimistic rounds, remaining work runs under the write lock.</summary>
    /// <exception cref="RootedViewLegacyWriterException">An incompatible route arrived during
    /// publication. Stop outdated writers and resume the retained generation.</exception>
    public async Task<long> BackfillAsync(CancellationToken ct = default)
    {
        await using var lease = await AcquireOperator(ct);
        return await onSession(lease.Connection).Build(ct);
    }

    async Task<long> Build(CancellationToken ct)
    {
        // Registration returns the existing ID on resume. A cursor alone cannot
        // prove freshness because replay may already have written beyond it.
        var proposed = Guid.NewGuid();
        var (generation, cursor) = await BeginBuild(proposed, ct);
        var mode = sourceOnlyStore && generation == proposed ? WriteMode.FreshScan : WriteMode.Scan;
        var count = await Scan(generation, cursor, mode, ct);
        for (var round = 0; round < maxReplayRounds; round++)
        {
            await ReplayRound(generation, WriteMode.Replay, ct);
            if (await TryPublish(generation, drain: round == maxReplayRounds - 1, ct))
            {
                if (GroupDependenciesByRoot && StoresDependencies)
                    await RefreshDependencyStatistics(ct);
                return count;
            }
        }
        throw new InvalidOperationException("Final cutover did not publish.");
    }

    // A replacement changes the scope UUID for every root. Statistics for the
    // retired scope can make a sparse lookup scan the whole new generation.
    // Publication has committed and released the write gate. This maintenance
    // must not turn a successful cutover into a request to retry the rebuild.
    async Task RefreshDependencyStatistics(CancellationToken ct)
    {
        try
        {
            // An immediate SKIP_LOCKED can miss the new scope during autovacuum.
            // Bound the wait on this dedicated operator session, preserving a
            // stricter existing timeout. PostgreSQL reports lock_timeout in ms.
            await using var analyze = Command($"""
                select set_config('lock_timeout', least(nullif(setting::int, 0), 2000)::text, false)
                from pg_settings where name='lock_timeout';
                analyze {store}.cohesive_root_dependencies
                """);
            await analyze.ExecuteNonQueryAsync(ct);
        }
        catch (Exception error) when (error is NpgsqlException or OperationCanceledException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning(
                "Published rooted view {0}, but dependency statistics refresh failed: {1}", view, error.Message);
        }
    }

    async Task<(Guid Id, string Cursor)> BeginBuild(Guid proposed, CancellationToken ct)
    {
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await Gate(ct);
        // Register the candidate's lookup paths before scanning. A writer can then use both
        // source images to invalidate the new owner keys even when its own plan uses other keys.
        var lookupRoutes = routes.Values.ToDictionary(ShapeKey, LookupRoute.From);
        if (composition != null) lookupRoutes.Add("page", new("page", null));
        await using var begin = Command($"""
            insert into {store}.cohesive_root_generations as g (id,name,revision,last_root,lookup_routes)
            values ($1,$2,$3,'',$4::jsonb)
            on conflict (name, (last_root is null)) do update set lookup_routes=excluded.lookup_routes
            where g.revision=excluded.revision returning id,last_root
            """, proposed, view, revision, JsonSerializer.Serialize(lookupRoutes));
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
    // Preserve typed path segments, including field names containing the path separator.
    sealed record LookupRoute(string Id, FieldPath? Owner)
    {
        internal static LookupRoute From(RelationQueryTraversalInputContract edge) =>
            new(Route(edge), edge.Input.Direction == RelationshipTraversalDirection.Inverse
                ? edge.Definition.SourceReference : null);
    }

    static string ShapeKey(RelationQueryTraversalInputContract edge) =>
        JsonSerializer.Serialize(new[] { edge.ResultShape.GraphId.Value, edge.ResultShape.ShapeId.Value });

    static string Route(RelationQueryTraversalInputContract edge) =>
        JsonSerializer.Serialize(new[] { edge.ResultShape.GraphId.Value, edge.ResultShape.ShapeId.Value,
            edge.Input.Direction == RelationshipTraversalDirection.Inverse ? edge.Definition.SourceReference.ToString() : null });

    /// <summary>Export this relation and its delivery contract for workspace inspection.
    /// Reads the compiled binding without connecting, querying providers or inspecting application code.</summary>
    /// <returns>The relation document followed by its fingerprint-linked maintenance projection.</returns>
    /// <exception cref="ArgumentException">A change shape does not identify exactly one input.</exception>
    /// <exception cref="InvalidOperationException">A route lacks a unique identity.</exception>
    public JsonElement[] ExportInspection() => relation.ExportMaintenance(view, sourceQueries.ContainsKey,
        [new(nameof(ApplyAsync), "adapter", System.Data.IsolationLevel.ReadCommitted.ToString(),
            ChangeSource.MaxCachedRoots > 0 ? ChangeSource.MaxCachedRoots : null),
         new(nameof(ApplyOrderedAsync), "adapter", System.Data.IsolationLevel.ReadCommitted.ToString()),
         new(nameof(ApplyInTransactionAsync), "caller", System.Data.IsolationLevel.ReadCommitted.ToString())]);

    /// <summary>Atomically refresh the published view and record lookup invalidations for any private build.
    /// Deliver changes through the published revision after source commit. Retry failures before acknowledging.
    /// One change per view can run at a time, including provider reads and all affected pages.
    /// With an ordered ChangeSource, supply complete images in order across all inputs.</summary>
    /// <typeparam name="T">The root or traversal input type.</typeparam>
    /// <param name="before">Committed previous image, or null for an insert.</param>
    /// <param name="after">Committed new image, or null for a delete.</param>
    /// <param name="ct">Cancels the refresh.</param>
    /// <returns>The number of affected roots.</returns>
    /// <exception cref="InvalidOperationException">No generation has been published.</exception>
    /// <exception cref="RootedViewRevisionChangedException">The published revision changed.
    /// Rebind to the indicated revision and retry the unacknowledged delivery.</exception>
    public async Task<long> ApplyAsync<T>(T? before, T? after, CancellationToken ct = default) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (!HandlesChange<T>()) return 0;

        if (ChangeSource.MaxCachedRoots > 0)
            return await ApplyOrderedAsync(before, after, ct);
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var count = await ApplyInTransactionAsync(transaction, before, after, ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    /// <summary>Apply a nonempty batch of committed changes for one input type in one transaction.
    /// Refresh each affected root once using current source data. Use individual calls when each
    /// delivery must produce its own write. Acknowledge the batch only after commit.</summary>
    /// <returns>Distinct affected roots, including requested root deletions.</returns>
    public async Task<long> ApplyBatchAsync<T>(IReadOnlyList<(T? Before, T? After)> changes,
        CancellationToken ct = default) where T : class
    {
        var batch = Snapshot(changes, ct);
        if (!HandlesChange<T>()) return 0;
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var count = await ApplyCore(transaction, null, null, batch, ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    /// <summary>Stage one input batch alongside a checkpoint in a caller-owned read-committed transaction.
    /// Roll back the entire transaction on failure. Keep the supplied images immutable until completion.</summary>
    /// <returns>Distinct affected roots, including requested root deletions.</returns>
    public Task<long> ApplyBatchInTransactionAsync<T>(NpgsqlTransaction transaction,
        IReadOnlyList<(T? Before, T? After)> changes, CancellationToken ct = default) where T : class =>
        ApplyCore(transaction, null, null, Snapshot(changes, ct), ct);

    static (T? Before, T? After)[] Snapshot<T>(IReadOnlyList<(T? Before, T? After)> changes,
        CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(changes);
        ct.ThrowIfCancellationRequested();
        if (changes.Count == 0)
            throw new ArgumentException("Supply at least one change.", nameof(changes));
        return changes.ToArray();
    }

    /// <summary>Stage a refresh alongside a checkpoint in a caller-owned transaction.
    /// The view write lock lasts until the caller commits or rolls back. Roll back the
    /// entire transaction on any failure, including cancellation or provider errors.</summary>
    /// <param name="transaction">Active read-committed transaction on the bound view connection.</param>
    /// <typeparam name="T">The root or traversal input type.</typeparam>
    /// <param name="before">Committed previous image, or null for an insert.</param>
    /// <param name="after">Committed new image, or null for a delete.</param>
    /// <param name="ct">Cancels the refresh.</param>
    /// <returns>The number of affected roots.</returns>
    /// <exception cref="InvalidOperationException">No generation has been published.</exception>
    /// <exception cref="ArgumentException">The transaction belongs to another connection or uses another isolation level.</exception>
    /// <exception cref="RootedViewRevisionChangedException">Rebind to the published revision and retry the delivery.</exception>
    public Task<long> ApplyInTransactionAsync<T>(NpgsqlTransaction transaction, T? before, T? after,
        CancellationToken ct = default) where T : class =>
        ApplyCore(transaction, before, after, null, ct);

    async Task<long> ApplyCore<T>(NpgsqlTransaction transaction, T? before, T? after,
        (T? Before, T? After)[]? batch, CancellationToken ct, OrderedDelivery? delivery = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction.Connection != sql || transaction.IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
            throw new ArgumentException("Use a read-committed transaction on the rooted view connection.", nameof(transaction));
        // Keep single deliveries allocation-free apart from the existing key extraction.
        // Validate every pair before deduplicating, even when a previous pair has the same owner.
        PageRoute? pageRoute = null;
        composition?.Routes.TryGetValue(typeof(T), out pageRoute);
        ct.ThrowIfCancellationRequested();
        if (!HandlesChange<T>()) return 0;
        var keys = pageRoute != null ? PageKeys(pageRoute, before, after, batch, ct)
            : batch is null ? relation.ChangeKeys(before, after) : BatchKeys(batch, null, ct);
        RelationQueryTraversalInputContract? edge = null;
        if (pageRoute == null && typeof(T) != typeof(TRoot))
        {
            var input = relation.TraversalInput<T>();
            edge = relation.Plan.InputContract.Traversals.Single(t => t.Input.Id == input);
        }
        var publication = await LockPublicationAsync(transaction, edge, ct, delivery, pageRoute);
        if (edge is not null && delivery is not null && before is not null && after is not null && keys.Length == 1
            && !relation.SharesLookup(edge.ResultShape))
            delivery.Edit = relation.AdmitEdit(relation.ChangeRoute<T>(), before, after);
        string[] ReplayKeys(LookupRoute route) => batch is null
            ? relation.LookupKeys(before, after, route.Owner)
            : BatchKeys(batch, route, ct);
        return await ApplyKeysAsync(publication, edge, keys, ReplayKeys, ct, delivery, pageRoute);
    }

    // The transaction holds the gate across every delivery in this page.
    async Task<(Guid Generation, Guid? Building, LookupRoute? Candidate)> LockPublicationAsync(
        NpgsqlTransaction transaction, RelationQueryTraversalInputContract? edge, CancellationToken ct, OrderedDelivery? delivery = null, PageRoute? pageRoute = null)
    {
        // Keep separate READ COMMITTED statements so a queued writer takes its
        // generation snapshot after the lock is granted, even in a single batch.
        await using var current = new NpgsqlBatch(sql, transaction);
        Add(current, WriteGateSql, writeLock);
        Add(current, $"""
            select live.id, live.revision, build.id, build.lookup_routes is not null,
                   build.lookup_routes ->> $2::text, build.revision, build.lookup_routes ->> 'page'{(delivery is null ? "" : ", pg_current_xact_id()::text::bigint")}
            from {store}.cohesive_root_generations live
            left join {store}.cohesive_root_generations build on build.name=live.name and build.last_root is not null
            where live.name=$1 and live.last_root is null
            """, view, edge is null ? "" : ShapeKey(edge));
        Guid generation;
        Guid? building;
        LookupRoute? candidateRoute;
        await using (var reader = await current.ExecuteReaderAsync(ct))
        {
            if (!await reader.NextResultAsync(ct) || !await reader.ReadAsync(ct))
                throw new InvalidOperationException("Complete the initial backfill before applying changes.");
            var published = reader.GetString(1);
            if (published != revision)
                throw new RootedViewRevisionChangedException(view, revision, published);
            generation = reader.GetGuid(0);
            if (delivery is not null)
            {
                delivery.Generation = generation;
                delivery.Transaction = reader.GetInt64(7);
            }
            building = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            // A resumed v2 build has no metadata until its first v3 registration. Retain
            // the old invalidation so optimistic replay can repair it outside the gate.
            // Application-composed paths cannot be translated across revisions from
            // persisted column metadata. Do not acknowledge an unreplayable delivery.
            if (building != null && (composition != null || !reader.IsDBNull(6)) && reader.GetString(5) != revision)
                throw new InvalidOperationException("Pause deliveries during a cross-revision composed rebuild and retry after cutover.");
            if (pageRoute != null)
                candidateRoute = new(pageRoute.Id, null);
            else if (edge == null)
                candidateRoute = new("", null);
            else if (!reader.GetBoolean(3))
                candidateRoute = LookupRoute.From(edge);
            else
                candidateRoute = reader.IsDBNull(4) ? null
                    : JsonSerializer.Deserialize<LookupRoute>(reader.GetString(4))
                        ?? throw new InvalidOperationException("Invalid build lookup metadata.");
        }
        return (generation, building, candidateRoute);
    }

    async Task<long> ApplyKeysAsync((Guid Generation, Guid? Building, LookupRoute? Candidate) publication,
        RelationQueryTraversalInputContract? edge, string[] keys, Func<LookupRoute, string[]> replayKeys, CancellationToken ct,
        OrderedDelivery? delivery = null, PageRoute? pageRoute = null)
    {
        var (generation, building, candidateRoute) = publication;
        if (building is Guid target && candidateRoute != null)
        {
            // A build can group the very same input by an entirely different field.
            var pendingKeys = edge != null && candidateRoute != LookupRoute.From(edge)
                ? replayKeys(candidateRoute)
                : keys;
            await using var log = Command($"""
                insert into {store}.cohesive_root_pending(scope, route, lookup)
                select $1, $2, k from unnest($3::text[]) keys(k)
                on conflict(scope, route, lookup) do update set receipt=default
                """, target, candidateRoute.Id, pendingKeys);
            await log.ExecuteNonQueryAsync(ct);
        }
        if (pageRoute != null)
            return keys.Length == 0 ? 0 : await Refresh(generation, pageRoute.Id, keys, WriteMode.Atomic, ct);
        long count;
        if (edge is null)
        {
            foreach (var chunk in keys.Chunk(pageSize))
                await Replace(generation, [.. chunk], WriteMode.Atomic, ct);
            count = keys.Length;
        }
        else
        {
            count = await Refresh(generation, edge.Input.Id.Value, keys, WriteMode.Atomic, ct, delivery);
        }
        return count;
    }

    static string[] PageKeys<T>(PageRoute route, T? before, T? after,
        (T? Before, T? After)[]? batch, CancellationToken ct) where T : class
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Collect(T? oldRow, T? newRow)
        {
            ct.ThrowIfCancellationRequested();
            if (oldRow == null && newRow == null) throw new ArgumentException("Supply a change image.");
            if (route.History is { } version)
            {
                foreach (var window in HistoryKey.Windows(oldRow, newRow, version))
                    keys.Add(JsonSerializer.Serialize(window));
                return;
            }
            if (oldRow != null && route.ChangeKey(oldRow) is { } oldKey) keys.Add(oldKey);
            if (newRow != null && route.ChangeKey(newRow) is { } newKey) keys.Add(newKey);
        }
        if (batch == null) Collect(before, after);
        else foreach (var change in batch) Collect(change.Before, change.After);
        return [.. keys];
    }

    string[] BatchKeys<T>((T? Before, T? After)[] batch, LookupRoute? candidate, CancellationToken ct)
        where T : class
    {
        var owner = candidate is null ? relation.ChangeOwner<T>() : candidate.Owner;
        var readKey = relation.PrepareLookup<T>(owner);
        var keys = new HashSet<string>(batch.Length, StringComparer.Ordinal);
        foreach (var (before, after) in batch)
        {
            ct.ThrowIfCancellationRequested();
            if (before is null && after is null)
                throw new ArgumentException("At least one change image is required.");
            if (before != null) keys.Add(readKey(before));
            if (after != null) keys.Add(readKey(after));
        }
        return [.. keys];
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
        string[] known = ["", .. routes.Keys, .. composition?.Routes.Values.Select(r => r.Id) ?? []];
        var unmatched = $"from {store}.cohesive_root_pending where scope=$1 and receipt <= $2 and route <> all($3)";
        await using var check = Command($"select 1 {unmatched} limit 1", generation, through, known);
        if (await check.ExecuteScalarAsync(ct) != null)
        {
            if (mode == WriteMode.Atomic)
                throw new RootedViewLegacyWriterException(view, generation);
            await Scan(generation, "", WriteMode.Replay, ct);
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
        else if (composition?.Routes.Values.Any(r => r.Id == route) == true)
            await Refresh(generation, route, [lookup], mode, ct);
        else
        {
            var edge = routes[route];
            await Refresh(generation, edge.Input.Id.Value, [lookup], mode, ct);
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
            left join {store}.{Documents} d on d.scope=g.id and d.root=$3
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

    async Task<long> Scan(Guid generation, string cursor, WriteMode mode, CancellationToken ct)
    {
        long count = 0;
        while (true)
        {
            // Read the cursor and root from the same row. Preserve the original column
            // order for callers mapping by ordinal and close the reader before lookups.
            List<string> ids = [];
            List<TRoot> roots = [];
            await using (var page = Command($"""
                select * from {table} where {key} collate "C" > $1 order by {key} collate "C" limit $2
                """, cursor, pageSize))
            await using (var reader = await page.ExecuteReaderAsync(ct))
            {
                var ordinal = reader.GetOrdinal(keyColumn);
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetString(ordinal));
                    roots.Add(read(reader));
                }
            }
            if (ids.Count == 0)
                return count;
            await ReplacePage(generation, ids, roots, mode, ct);
            cursor = ids[^1];
            count += ids.Count;
        }
    }

    string ReversePageSql(int keyCount)
    {
        // One row per (scope, root) already guarantees uniqueness. Expose the key
        // to the planner so it can use array statistics and stop at the page limit.
        if (GroupDependenciesByRoot && keyCount == 1)
            return $"""
                select root from {store}.cohesive_root_dependencies
                where scope=$1 and root > $2 and keys @> array[{DependencyToken("$5", "$4[1]")}]
                order by root limit $3
                """;

        var requests = GroupDependenciesByRoot
            ? "(select $5::text as input_id, lookup from unnest($4::text[]) u(lookup)) k"
            : "unnest($4::text[]) k(lookup)";
        var predicate = GroupDependenciesByRoot
            ? $"keys @> array[{DependencyToken()}]"
            : "input_id=$5 and lookup=k.lookup";
        return $"""
                select distinct d.root from {requests}
                cross join lateral (
                    select root from {store}.cohesive_root_dependencies
                    where scope=$1 and {predicate} and root > $2 order by root limit $3
                ) d order by d.root limit $3
                """;
    }

    async Task<long> Refresh(Guid generation, string input, string[] keys, WriteMode mode, CancellationToken ct,
        OrderedDelivery? delivery = null)
    {
        long count = 0;
        var cursor = "";
        var direct = sourceQueries.GetValueOrDefault(input);
        // A direct inverse key already identifies its only possible root. A missing
        // owner matches no source rows. Only a root change should delete its document.
        if (delivery is null && direct is { DirectOwner: true })
        {
            if (keys.Length <= pageSize)
                return await RefreshOwners(generation, keys, mode, ct);
            foreach (var chunk in keys.Chunk(pageSize))
                count += await RefreshOwners(generation, chunk, mode, ct);
            return count;
        }
        var query = direct is null ? ReversePageSql(keys.Length)
            : keys.Length == 1 ? direct.Single : direct.Multiple;
        while (true)
        {
            List<string> ids = [];
            await using (var page = direct is null
                ? Command(query, generation, cursor, pageSize, keys, input)
                : Command(query, cursor, keys.Length == 1 ? (object)keys[0] : keys, pageSize))
            await using (var reader = await page.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                    ids.Add(reader.GetString(0));
            }
            if (ids.Count == 0)
                return count;
            // A composed reader must acquire and retain its external memberships on each refresh.
            if (composition is null && delivery is not null && ids.Count == 1)
                await RefreshOrdered(generation, ids[0], delivery, ct);
            else
                await Replace(generation, ids, mode, ct);
            cursor = ids[^1];
            count += ids.Count;
        }
    }

    async Task<int> RefreshOwners(Guid generation, string[] keys, WriteMode mode, CancellationToken ct)
    {
        // A direct inverse lookup can match only a subset of the requested owners.
        // Read IDs and rows in the same statement, including when a source delete races delivery.
        var matched = new List<string>(keys.Length);
        var roots = await ReadOwners(keys, ct, matched);
        if (matched.Count > 0)
            await ReplacePage(generation, matched, roots, mode, ct);
        return matched.Count;
    }

    async Task Replace(Guid generation, List<string> ids, WriteMode mode, CancellationToken ct)
    {
        var roots = await ReadOwners(ids.ToArray(), ct);
        await ReplacePage(generation, ids, roots, mode, ct);
    }

    async Task<List<TRoot>> ReadOwners(string[] ids, CancellationToken ct, List<string>? matched = null)
    {
        var roots = new List<TRoot>(ids.Length);
        await using (var query = Command($"select * from {table} where {key} = any($1) limit $2", ids, (long)ids.Length + 1))
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            var ordinal = matched == null ? -1 : reader.GetOrdinal(keyColumn);
            while (await reader.ReadAsync(ct))
            {
                matched?.Add(reader.GetString(ordinal));
                roots.Add(read(reader));
            }
        }
        return roots;
    }

    async Task ReplacePage(Guid generation, List<string> ids, List<TRoot> roots, WriteMode mode, CancellationToken ct)
    {
        var prepared = composition == null ? null : await composition.Prepare(sql, roots.AsReadOnly(), sources, ct);
        var remaining = limits.Dependencies - (prepared?.DependencyCount ?? 0);
        if (prepared != null && remaining <= 0) throw new InvalidOperationException("Page dependency limit exceeded.");
        var page = await relation.ReadPageAsync(roots, prepared?.Sources ?? sources,
            prepared == null ? limits : limits with { Dependencies = remaining }, retainDependency, ct);
        if (prepared is not null)
        {
            prepared.Dependencies.UnionWith(page.Dependencies);
            page = page with { Dependencies = prepared.Dependencies };
        }
        await PersistPage(generation, ids, mode, page, ct);
    }

    async Task PersistPage(Guid generation, List<string> ids, WriteMode mode, RootedPage<TDocument> page,
        CancellationToken ct)
    {
        var present = page.RootIds.ToHashSet(StringComparer.Ordinal);
        if (!present.IsSubsetOf(ids.ToHashSet(StringComparer.Ordinal)))
            throw new InvalidOperationException("Root reader returned unrelated identities.");
        var bodies = page.Rows.ToDictionary(documentId);
        if (bodies.Keys.Any(id => !present.Contains(id)))
            throw new InvalidOperationException("A document identity must be its root key.");

        await Persist(generation, ids, mode, present, bodies, page.Dependencies, ct);
    }

    // One idle buffer per view. Active commands own their memory until Npgsql finishes
    // writing the batch. A failed or cancelled batch never returns its buffer.
    DocumentBuffer? idleDocuments;

    internal sealed class DocumentBuffer
    {
        readonly ArrayBufferWriter<byte> bytes = new(32 * 1024);
        readonly Utf8JsonWriter writer;

        internal DocumentBuffer() => writer = new(bytes);

        internal bool CanReuse => bytes.Capacity <= 128 * 1024;

        internal ReadOnlyMemory<byte>?[] Encode(string[] roots, Dictionary<string, TDocument> bodies)
        {
            bytes.ResetWrittenCount();
            var values = new ReadOnlyMemory<byte>?[roots.Length];
            for (var i = 0; i < roots.Length; i++)
            {
                if (!bodies.TryGetValue(roots[i], out var document)) continue;
                var offset = bytes.WrittenCount;
                writer.Reset(bytes);
                JsonSerializer.Serialize(writer, document);
                writer.Flush();
                // Each slice keeps its own backing array alive if a later document grows the buffer.
                var value = bytes.WrittenMemory[offset..];
                if (!value.Span.SequenceEqual("null"u8)) values[i] = value;
            }
            return values;
        }
    }

    internal DocumentBuffer? AddDocuments(NpgsqlBatch batch, Guid generation, HashSet<string> present,
        Dictionary<string, TDocument> bodies, bool freshScan)
    {
        // Only a new source-only generation scans keys exactly once before replay.
        var roots = present.ToArray();
        var conflict = freshScan ? "" : "on conflict (scope, root) do update set body=excluded.body";
        var command = Add(batch, $"""
            insert into {store}.{Documents}
            select $1, root, body::jsonb from unnest($2::text[], $3::text[]) d(root, body)
            {conflict}
            """, generation, roots);

        // Raw text parameters bypass driver transcoding. Keep the string path for other
        // session encodings. In both paths a filtered root retains a SQL NULL anchor.
        if (sql.PostgresParameters.TryGetValue("client_encoding", out var encoding) && encoding == "UTF8")
        {
            var buffer = Interlocked.Exchange(ref idleDocuments, null) ?? new DocumentBuffer();
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, buffer.Encode(roots, bodies));
            return buffer;
        }

        var documents = new string?[roots.Length];
        for (var i = 0; i < roots.Length; i++)
            if (bodies.TryGetValue(roots[i], out var document))
            {
                var json = JsonSerializer.Serialize(document);
                documents[i] = json == "null" ? null : json;
            }
        command.Parameters.AddWithValue(documents);
        return null;
    }

    async Task Persist(Guid generation, List<string> ids, WriteMode mode, HashSet<string> present,
        Dictionary<string, TDocument> bodies, IReadOnlyCollection<RootDependency> dependencies, CancellationToken ct)
    {
        // Live changes and the final drain own their transaction. Other passes commit per page.
        await using var transaction = mode == WriteMode.Atomic ? null : await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        // A resumed scan may revisit rows written by an interrupted replay. Delete only
        // missing documents so the foreign key retains dependencies for surviving roots.
        await using var batch = new NpgsqlBatch(sql);
        if (present.Count != ids.Count)
            Add(batch, $"delete from {store}.{Documents} where scope=$1 and root=any($2)",
                generation, ids.Except(present, StringComparer.Ordinal).ToArray());
        var buffer = AddDocuments(batch, generation, present, bodies, mode == WriteMode.FreshScan);

        if (StoresDependencies)
            AddDependencies(batch, mode, generation, present, dependencies);
        var advance = mode is WriteMode.Scan or WriteMode.FreshScan ? Add(batch, $"""
            update {store}.cohesive_root_generations set last_root=$2 where id=$1 and last_root is not null
            """, generation, ids[^1]) : null;
        await batch.ExecuteNonQueryAsync(ct);
        if (buffer is { CanReuse: true })
            Interlocked.CompareExchange(ref idleDocuments, buffer, null);
        if (advance is not null && advance.Rows != 1)
            throw new InvalidOperationException("Cannot checkpoint an inactive build.");
        if (transaction != null)
            await transaction.CommitAsync(ct);
    }

    static NpgsqlBatchCommand Add(NpgsqlBatch batch, string text, params object[] values)
    {
        var command = new NpgsqlBatchCommand(text);
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
        batch.BatchCommands.Add(command);
        return command;
    }

    void AddDependencies(NpgsqlBatch batch, WriteMode mode, Guid generation, HashSet<string> present,
        IReadOnlyCollection<RootDependency> dependencies)
    {
        // Fill the columns together so PostgreSQL can zip them without JSON field names or parsing.
        var inputs = new string[dependencies.Count];
        var lookups = new string[inputs.Length];
        var owners = new string[inputs.Length];
        var position = 0;
        foreach (var dependency in dependencies)
        {
            inputs[position] = dependency.Input.Value;
            lookups[position] = dependency.Key;
            owners[position] = dependency.Root;
            position++;
        }
        // The write gate (live) or generation lease (rebuild) serializes changes. Compare
        // only this page against one snapshot, so retained keys require no delete or insert.
        // Drive the grouped upsert from every present root. Losing the final
        // lookup clears its old array. Missing roots already cascaded above.
        // ON CONFLICT locks the tuple before its WHERE check, even for an
        // identical array. Probe the unique (scope, root) row first for changes
        // and replay. A fresh scan normally has no existing rows to compare.
        var changed = GroupDependenciesByRoot && mode != WriteMode.Scan ? $"""
            where (select prior.keys from {store}.cohesive_root_dependencies prior
                   where prior.scope=$1 and prior.root=r.id)
                is distinct from coalesce(p.keys, array[]::text[])
            """ : "";
        var query = GroupDependenciesByRoot ? $"""
            with packed as (
                select root collate "C" as root,
                    array_agg({DependencyToken()} order by input_id collate "C", lookup collate "C") as keys
                from unnest($2::text[], $3::text[], $4::text[]) d(input_id, lookup, root)
                group by root collate "C"
            )
            insert into {store}.cohesive_root_dependencies as stored(scope,root,keys)
            select $1, r.id, coalesce(p.keys, array[]::text[])
            from unnest($5::text[]) r(id) left join packed p on p.root=r.id
            {changed}
            on conflict(scope,root) do update set keys=excluded.keys
            where stored.keys is distinct from excluded.keys
            """ : $"""
            with wanted as (
                select input_id, lookup, root collate "C" as root
                from unnest($2::text[], $3::text[], $4::text[]) d(input_id, lookup, root)
            ), existing as (
                select input_id, lookup, root from {store}.cohesive_root_dependencies
                where scope=$1 and root=any($5)
            ), removed as (
                delete from {store}.cohesive_root_dependencies d
                using (select * from existing except select * from wanted) stale
                where d.scope=$1 and (d.input_id,d.lookup,d.root)=(stale.input_id,stale.lookup,stale.root)
            )
            insert into {store}.cohesive_root_dependencies (scope, input_id, lookup, root)
            select $1, added.* from (select * from wanted except select * from existing) added
            """;
        Add(batch, query, generation, inputs, lookups, owners, present.ToArray());
    }

    NpgsqlCommand Command(string text, params object[] values)
    {
        var command = new NpgsqlCommand(text, sql);
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
        return command;
    }
}
