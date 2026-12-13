using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>PostgreSQL document index for one rooted relation over a table with a unique nonempty text key.
/// Use one serialized writer and a stable source partition per view name. The caller owns the open connection.</summary>
public sealed class PostgresRootedView<TRoot, TDocument> where TRoot : class where TDocument : class
{
    readonly NpgsqlConnection sql;
    readonly RootedRelation<TDocument> relation;
    readonly RootedPageSources sources;
    readonly Func<NpgsqlDataReader, TRoot> read;
    readonly Func<TDocument, string> documentId;
    readonly string view;
    readonly string revision;
    readonly string store;
    readonly string table;
    readonly string key;
    readonly int pageSize;
    readonly RootedPageLimits limits;

    /// <summary>Bind the root table and document key. The view name identifies the partition and binding revision.
    /// The compiled plan fingerprint additionally separates changes to relation semantics.</summary>
    public PostgresRootedView(NpgsqlConnection sql, string name, RootedRelation<TDocument> relation,
        RootedPageSources sources, string rootTable, string rootKey, Func<NpgsqlDataReader, TRoot> read,
        Func<TDocument, string> documentId, RootedPageLimits limits, string schema = "public", string? storageSchema = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.Roots);
        this.sql = sql ?? throw new ArgumentNullException(nameof(sql));
        this.relation = relation ?? throw new ArgumentNullException(nameof(relation));
        this.sources = sources ?? throw new ArgumentNullException(nameof(sources));
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.documentId = documentId ?? throw new ArgumentNullException(nameof(documentId));
        pageSize = limits.Roots;
        this.limits = limits;
        store = Quote(storageSchema ?? schema);
        table = Quote(schema) + "." + Quote(rootTable);
        key = Quote(rootKey);
        var plan = RelationQueryCompiledPlanReference.From(relation.Plan);
        view = name;
        revision = RelationQueryCompiledPlanReferenceFingerprinter.Compute(plan).Value;
    }

    static string Quote(string value) => PostgresSqlDialect.Identifier(value).ToSql(PostgresSqlDialect.Instance);

    /// <summary>Install the versioned store in the selected schema. Unknown or unversioned
    /// tables are never adopted. Initialize once before using a store.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var transaction = await sql.BeginTransactionAsync(ct);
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
        else if (version is not 1)
            throw new InvalidOperationException($"Unsupported rooted view schema version {version}.");
        await transaction.CommitAsync(ct);
    }

    /// <summary>Build or resume a private generation. Publish and retire the previous generation atomically.
    /// Returns the number of current roots processed during this invocation.</summary>
    public async Task<long> BackfillAsync(CancellationToken ct = default)
    {
        // A non-null cursor denotes a build (empty before page one). Never resume another plan.
        await using var begin = Command($"""
            insert into {store}.cohesive_root_generations as g values ($1,$2,$3,'')
            on conflict (name, (last_root is null)) do update set name=g.name
            where g.revision=excluded.revision returning id,last_root
            """, Guid.NewGuid(), view, revision);
        Guid generation;
        string cursor;
        await using (var reader = await begin.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("A different revision has an unfinished backfill.");
            generation = reader.GetGuid(0);
            cursor = reader.GetString(1);
        }
        var count = await Refresh(generation, cursor, null, [], ct);
        await using var transaction = await sql.BeginTransactionAsync(ct);
        await using var retire = Command($"delete from {store}.cohesive_root_generations where name=$1 and last_root is null", view);
        await retire.ExecuteNonQueryAsync(ct);
        await using var publish = Command($"update {store}.cohesive_root_generations set last_root=null where id=$1 and last_root is not null", generation);
        if (await publish.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Build generation disappeared before publication.");
        await transaction.CommitAsync(ct);
        return count;
    }

    /// <summary>Apply a change to a completed matching build. Replay the complete change after failure.</summary>
    public async Task<long> ApplyAsync<T>(T? before, T? after, CancellationToken ct = default) where T : class
    {
        await using var current = Command($"""
            select id from {store}.cohesive_root_generations where name=$1 and revision=$2 and last_root is null
            and not exists (select from {store}.cohesive_root_generations where name=$1 and last_root is not null)
            """, view, revision);
        if (await current.ExecuteScalarAsync(ct) is not Guid generation)
            throw new InvalidOperationException("Complete a backfill of this revision before applying changes.");
        var keys = relation.ChangeKeys(before, after);
        if (typeof(T) == typeof(TRoot))
        {
            foreach (var chunk in keys.Chunk(pageSize))
                await Replace(generation, [.. chunk], false, ct);
            return keys.Length;
        }
        return await Refresh(generation, "", relation.TraversalInput<T>().Value, keys, ct);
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

    async Task<long> Refresh(Guid generation, string cursor, string? input, string[] keys, CancellationToken ct)
    {
        long count = 0;
        while (true)
        {
            var ids = await Next(generation, input, keys, cursor, ct);
            if (ids.Count == 0)
                return count;
            await Replace(generation, ids, input is null, ct);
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

    async Task Replace(Guid generation, List<string> ids, bool backfill, CancellationToken ct)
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

        await using var transaction = await sql.BeginTransactionAsync(ct);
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
        if (backfill)
        {
            await using var advance = Command($"""
                update {store}.cohesive_root_generations set last_root=$2 where id=$1 and last_root is not null
                """, generation, ids[^1]);
            if (await advance.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Cannot checkpoint an inactive build.");
        }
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
