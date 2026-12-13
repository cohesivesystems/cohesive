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
    readonly string table;
    readonly string key;
    readonly int pageSize;
    readonly int maximumRows;

    /// <summary>Bind the root table and document key. The view name identifies the partition and binding revision.
    /// The compiled plan fingerprint additionally separates changes to relation semantics.</summary>
    public PostgresRootedView(NpgsqlConnection sql, string name, RootedRelation<TDocument> relation,
        RootedPageSources sources, string rootTable, string rootKey, Func<NpgsqlDataReader, TRoot> read,
        Func<TDocument, string> documentId, int pageSize, int maximumRows, string schema = "public")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumRows, pageSize);
        this.sql = sql ?? throw new ArgumentNullException(nameof(sql));
        this.relation = relation ?? throw new ArgumentNullException(nameof(relation));
        this.sources = sources ?? throw new ArgumentNullException(nameof(sources));
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.documentId = documentId ?? throw new ArgumentNullException(nameof(documentId));
        this.pageSize = pageSize;
        this.maximumRows = maximumRows;
        table = Quote(schema) + "." + Quote(rootTable);
        key = Quote(rootKey);
        var plan = RelationQueryCompiledPlanReference.From(relation.Plan);
        view = name + "/" + RelationQueryCompiledPlanReferenceFingerprinter.Compute(plan).Value;
    }

    static string Quote(string value) => PostgresSqlDialect.Identifier(value).ToSql(PostgresSqlDialect.Instance);

    /// <summary>Install shared adapter tables. A null body retains lookup dependencies for a filtered root.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var command = new NpgsqlCommand("""
            create table if not exists public.cohesive_root_documents (
                scope text, root text collate "C", body jsonb, primary key(scope, root));
            create table if not exists public.cohesive_root_dependencies (
                scope text, source text, lookup text, root text collate "C",
                primary key(scope, source, lookup, root),
                foreign key(scope, root) references public.cohesive_root_documents on delete cascade);
            create index if not exists cohesive_root_dependencies_by_root
                on public.cohesive_root_dependencies(scope, root);
            create table if not exists public.cohesive_root_backfills (
                scope text primary key, last_root text collate "C" not null);
            """, sql);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Start or resume a settled-source scan. Returns keys processed in this invocation, including removed roots.</summary>
    public Task<long> BackfillAsync(CancellationToken ct = default) => Refresh(null, [], ct);

    /// <summary>Refresh affected roots using old and new lookup keys. Replay the complete change after failure.
    /// Returns the number of distinct root keys processed.</summary>
    public Task<long> ApplyAsync<T>(T? before, T? after, CancellationToken ct = default) where T : class =>
        Refresh(typeof(T), relation.ChangeKeys(before, after), ct);

    /// <summary>Read a published document or return null if absent.</summary>
    public async Task<TDocument?> GetAsync(string root, CancellationToken ct = default)
    {
        await using var command = Command("select body::text from public.cohesive_root_documents where scope=$1 and root=$2", view, root);
        return await command.ExecuteScalarAsync(ct) is string body ? JsonSerializer.Deserialize<TDocument>(body) : null;
    }

    async Task<long> Refresh(Type? source, string[] keys, CancellationToken ct)
    {
        await using var progress = Command("select last_root from public.cohesive_root_backfills where scope=$1", view);
        var saved = await progress.ExecuteScalarAsync(ct) as string;
        if (source != null && saved != null)
            throw new InvalidOperationException("Finish the interrupted backfill before applying changes.");
        var cursor = saved ?? "";
        long count = 0;
        while (true)
        {
            var ids = await Next(source, keys, cursor, ct);
            if (ids.Count == 0)
                break;
            await Replace(ids, source is null, ct);
            cursor = ids[^1];
            count += ids.Count;
        }
        if (source is null)
        {
            await using var finish = Command("delete from public.cohesive_root_backfills where scope=$1", view);
            await finish.ExecuteNonQueryAsync(ct);
        }
        return count;
    }

    async Task<List<string>> Next(Type? source, string[] keys, string cursor, CancellationToken ct)
    {
        // Bound each ordered stream before merging. A removed root still appears in the prior index.
        if (source == typeof(TRoot))
            return keys.Where(k => string.CompareOrdinal(k, cursor) > 0).Order(StringComparer.Ordinal).Take(pageSize).ToList();
        await using var page = source is null
            ? Command($"""
                (select {key} collate "C" as root from {table} where {key} collate "C" > $2 order by 1 limit $3)
                union
                (select root from public.cohesive_root_documents where scope=$1 and root > $2 order by root limit $3)
                order by 1 limit $3
                """, view, cursor, pageSize)
            : Command("""
                select distinct d.root from unnest($4::text[]) k(lookup)
                cross join lateral (
                    select root from public.cohesive_root_dependencies
                    where scope=$1 and source=$5 and lookup=k.lookup and root > $2 order by root limit $3
                ) d order by d.root limit $3
                """, view, cursor, pageSize, keys, SourceId(source));
        List<string> result = [];
        await using var reader = await page.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetString(0));
        return result;
    }

    async Task Replace(List<string> ids, bool backfill, CancellationToken ct)
    {
        var roots = new List<TRoot>();
        var requested = ids.ToHashSet(StringComparer.Ordinal);
        await using (var query = Command($"select * from {table} where {key} = any($1) limit $2", ids.ToArray(), (long)ids.Count + 1))
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                roots.Add(read(reader));
        }
        var page = await relation.ReadPageAsync(roots, sources, maximumRows, ct);
        var present = page.RootIds.ToHashSet(StringComparer.Ordinal);
        if (!present.IsSubsetOf(requested))
            throw new InvalidOperationException("Root reader returned unrelated identities.");
        var bodies = page.Rows.ToDictionary(documentId);
        if (bodies.Keys.Any(id => !present.Contains(id)))
            throw new InvalidOperationException("A document identity must be its root key.");

        await using var transaction = await sql.BeginTransactionAsync(ct);
        await using var remove = Command("delete from public.cohesive_root_documents where scope=$1 and root=any($2)", view, ids.ToArray());
        await remove.ExecuteNonQueryAsync(ct);
        await using var write = Command("""
            insert into public.cohesive_root_documents
            select $1, root, body from jsonb_to_recordset($2::jsonb) d(root text, body jsonb)
            """, view, JsonSerializer.Serialize(present.Select(root => new { root, body = bodies.GetValueOrDefault(root) })));
        await write.ExecuteNonQueryAsync(ct);
        await using var index = Command("""
            insert into public.cohesive_root_dependencies
            select $1, source, lookup, root from jsonb_to_recordset($2::jsonb) d(source text, lookup text, root text)
            """, view, JsonSerializer.Serialize(page.Dependencies.Select(d =>
                new { source = SourceId(d.Source), lookup = d.Key, root = d.Root })));
        await index.ExecuteNonQueryAsync(ct);
        if (backfill)
        {
            await using var advance = Command("""
                insert into public.cohesive_root_backfills values ($1,$2)
                on conflict(scope) do update set last_root=excluded.last_root
                """, view, ids[^1]);
            await advance.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    static string SourceId(Type type) => type.Assembly.GetName().Name + "/" + type.FullName;

    NpgsqlCommand Command(string text, params object[] values)
    {
        var command = new NpgsqlCommand(text, sql);
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
        return command;
    }
}
