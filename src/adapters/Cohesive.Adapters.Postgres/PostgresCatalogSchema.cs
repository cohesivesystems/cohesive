using System.Collections.Immutable;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

// Native catalog requirements shared by product projection and storage-owned attachments.
internal sealed class PostgresCatalogSchema(ImmutableArray<PostgresCatalogSchema.Table> tables)
{
    internal const string PrimaryKey = "p";
    internal const string UniqueConstraint = "u";

    internal sealed record Column(string Name, string Type, bool Required, string? Collation = null, string? Identity = null, int? DefaultValue = null, bool DefaultNow = false);
    internal sealed record Key(ImmutableArray<string> Columns, string Kind = "", bool NullsDistinct = false);
    internal sealed record Reference(ImmutableArray<string> Columns, string Target, ImmutableArray<string> TargetColumns, string DiagnosticColumn);
    internal sealed record Check(string Field, string Operator, string Literal);
    internal sealed record Index(string Name, string Key, ImmutableArray<string> Include);
    internal sealed record Table(string Sql, ImmutableArray<Column> Columns, ImmutableArray<Key> Keys,
        ImmutableArray<Reference> References = default, ImmutableArray<Check> Checks = default,
        ImmutableArray<Index> Indexes = default, bool RequireDeterministicText = false);
    internal sealed record Admission(int MissingCount, Dictionary<string, HashSet<string>> FenceNames);

    internal async Task<Admission> ValidateAsync(NpgsqlDataSource database, PostgresSchemaInitialization policy, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var batch = database.CreateBatch();
        return await ValidateAsync(batch, policy, Scope.OwnedTable, token).ConfigureAwait(false);
    }

    internal async Task ValidateProjectionAsync(NpgsqlDataSource database, CancellationToken token)
    {
        await using var connection = await database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        await ValidateProjectionAsync(transaction, token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }

    // A read projection owns only its referenced columns. Leave caller transaction settings untouched.
    internal async Task ValidateProjectionAsync(NpgsqlTransaction transaction, CancellationToken token)
    {
        if (tables.IsEmpty) return;
        await using var batch = new NpgsqlBatch(transaction.Connection, transaction);
        await ValidateAsync(batch, PostgresSchemaInitialization.ValidateOnly, Scope.Projection, token).ConfigureAwait(false);
    }

    // A create command can share a legacy table with other writers and unrelated indexes.
    internal async Task ValidateCreatesAsync(NpgsqlDataSource database, CancellationToken token)
    {
        if (tables.IsEmpty) return;
        await using var batch = database.CreateBatch();
        await ValidateAsync(batch, PostgresSchemaInitialization.ValidateOnly, Scope.InsertPreflight, token).ConfigureAwait(false);
    }

    // Unlike a read projection, a creation batch needs the actual names reported on 23505.
    internal async Task<Admission> ValidateCreationKeysAsync(NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var batch = new NpgsqlBatch(transaction.Connection, transaction);
        return await ValidateAsync(batch, PostgresSchemaInitialization.ValidateOnly, Scope.Creation, token).ConfigureAwait(false);
    }

    enum Scope { OwnedTable, Projection, Creation, InsertPreflight }

    async Task<Admission> ValidateAsync(NpgsqlBatch batch, PostgresSchemaInitialization policy, Scope scope, CancellationToken token)
    {
        var create = scope == Scope.InsertPreflight;
        var projection = scope != Scope.OwnedTable;
        // A second unique index could fail before the intended identity fence. An
        // insert trigger could raise a violation on behalf of another operation.
        var creationFilter = scope == Scope.Creation ? """
            AND EXISTS (SELECT FROM pg_class t WHERE t.oid=i.indrelid AND t.relkind='r'
                        AND NOT t.relispartition AND NOT t.relhasrules)
            AND NOT EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid=i.indrelid AND NOT t.tgisinternal)
            AND NOT EXISTS (SELECT FROM pg_index u WHERE u.indrelid=i.indrelid
                            AND u.indexrelid<>i.indexrelid AND (u.indisunique OR u.indisexclusion))
            """ : "";
        if (!projection) Add("SELECT set_config('standard_conforming_strings','on',true)");
        var resultCounts = new int[tables.Length];
        var tableIndex = 0;
        foreach (var table in tables)
        {
            var start = batch.BatchCommands.Count;
            Add("SELECT to_regclass($1) IS NOT NULL", table.Sql);
            Add("""
                SELECT a.attname,format_type(a.atttypid,a.atttypmod),a.attnotnull,c.collname,n.nspname,a.attidentity::text,
                    CASE WHEN a.attgenerated = '' THEN pg_get_expr(d.adbin,d.adrelid) END, c.collisdeterministic, a.attgenerated::text
                FROM pg_attribute a LEFT JOIN pg_collation c ON c.oid=a.attcollation
                LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
                LEFT JOIN pg_namespace n ON n.oid=c.collnamespace
                WHERE a.attrelid=to_regclass($1) AND a.attnum>0 AND NOT a.attisdropped
                """, table.Sql);
            Add($"""
                SELECT array_agg(a.attname::text ORDER BY k.ordinality),coalesce(c.contype::text,''),index_class.relname,
                    NOT COALESCE((to_jsonb(i)->>'indnullsnotdistinct')::boolean,false), i.indimmediate
                FROM pg_index i JOIN pg_class index_class ON index_class.oid=i.indexrelid
                CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY k(attnum,ordinality)
                JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=k.attnum
                LEFT JOIN pg_constraint c ON c.conindid=i.indexrelid AND c.contype IN ('{PrimaryKey}','{UniqueConstraint}')
                WHERE i.indrelid=to_regclass($1) AND i.indisunique AND i.indisvalid AND i.indisready { (create ? "" : "AND i.indimmediate") }
                  AND i.indpred IS NULL AND i.indexprs IS NULL AND k.ordinality<=i.indnkeyatts
                  {creationFilter}
                GROUP BY i.indexrelid,i.indimmediate,c.contype,index_class.relname,NOT COALESCE((to_jsonb(i)->>'indnullsnotdistinct')::boolean,false)
                """, table.Sql);
            if (!table.References.IsDefaultOrEmpty)
                foreach (var reference in table.References)
                    Add("""
                        SELECT EXISTS(SELECT 1 FROM pg_constraint c WHERE c.contype='f' AND c.conrelid=to_regclass($1)
                        AND c.confrelid=to_regclass($2) AND c.convalidated AND NOT c.condeferrable
                        AND c.confupdtype='a' AND c.confdeltype='a' AND c.confmatchtype='s'
                        AND (SELECT array_agg(a.attname::text ORDER BY k.n) FROM unnest(c.conkey) WITH ORDINALITY k(id,n)
                          JOIN pg_attribute a ON a.attrelid=c.conrelid AND a.attnum=k.id)=$3
                        AND (SELECT array_agg(a.attname::text ORDER BY k.n) FROM unnest(c.confkey) WITH ORDINALITY k(id,n)
                          JOIN pg_attribute a ON a.attrelid=c.confrelid AND a.attnum=k.id)=$4)
                        """, table.Sql, reference.Target, reference.Columns.ToArray(), reference.TargetColumns.ToArray());
            if (!table.Checks.IsDefaultOrEmpty)
                foreach (var check in table.Checks)
                    Add("""
                        SELECT EXISTS(SELECT 1 FROM pg_constraint c WHERE c.contype='c'
                          AND c.conrelid=to_regclass($1) AND c.convalidated AND NOT c.connoinherit
                          AND pg_get_expr(c.conbin,c.conrelid) = format('(%I %s %s)', $2::text, $3::text, $4::text))
                        """, table.Sql, check.Field, check.Operator, check.Literal);
            if (!table.Indexes.IsDefaultOrEmpty)
                foreach (var index in table.Indexes)
                    Add("""
                        SELECT EXISTS (
                            SELECT 1 FROM pg_index i
                            JOIN pg_class idx ON idx.oid=i.indexrelid
                            JOIN pg_am am ON am.oid=idx.relam
                            JOIN pg_opclass op ON op.oid=i.indclass[0]
                            JOIN pg_attribute key ON key.attrelid=i.indrelid AND key.attnum=i.indkey[0]
                            WHERE i.indrelid=to_regclass($1) AND idx.relname::text=$2 AND am.amname='btree'
                              AND i.indisvalid AND i.indisready AND i.indislive AND NOT i.indisunique
                              AND i.indpred IS NULL AND i.indexprs IS NULL AND i.indnkeyatts=1
                              AND op.opcdefault AND i.indoption[0]=0 AND i.indcollation[0]=key.attcollation
                              AND ARRAY(SELECT a.attname::text FROM unnest(i.indkey) WITH ORDINALITY k(num,n)
                                        JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=k.num
                                        ORDER BY k.n)=$3)
                        """, table.Sql, index.Name, new[] { index.Key }.Concat(index.Include).ToArray());
            resultCounts[tableIndex++] = batch.BatchCommands.Count - start;
        }
        await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!projection) await reader.NextResultAsync(token).ConfigureAwait(false);
        var missing = 0;
        var fences = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        tableIndex = 0;
        foreach (var table in tables)
        {
            var resultCount = resultCounts[tableIndex++];
            await reader.ReadAsync(token).ConfigureAwait(false);
            var exists = reader.GetBoolean(0);
            if (!exists)
            {
                if (policy == PostgresSchemaInitialization.ValidateOnly) throw Failure(Diagnostic.TableMissing, table.Sql);
                missing++;
                for (var i = 0; i < resultCount; i++) await reader.NextResultAsync(token).ConfigureAwait(false);
                continue;
            }
            await reader.NextResultAsync(token).ConfigureAwait(false);
            var found = new Dictionary<string, (string Type, bool Required, string? Collation, string? Schema, string Identity, string? Default, bool Deterministic, string Generated)>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                found.Add(reader.GetString(0), (reader.GetString(1), reader.GetBoolean(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    !reader.IsDBNull(7) && reader.GetBoolean(7), reader.GetString(8)));
            foreach (var column in table.Columns)
            {
                if (!found.TryGetValue(column.Name, out var actual))
                    throw new PostgresSchemaValidationException(PostgresSchemaDiagnosticCodes.ColumnMismatch, table.Sql,
                        $"Missing column {table.Sql}.{column.Name}. Add {Describe(column.Type, column.Required)} in a reviewed migration.", column.Name);
                if (actual.Type != column.Type ||
                    (create ? actual.Generated != "" || actual.Identity == "a" || actual.Required && !column.Required
                            : actual.Required != column.Required))
                    throw new PostgresSchemaValidationException(PostgresSchemaDiagnosticCodes.ColumnMismatch, table.Sql,
                        $"Column {table.Sql}.{column.Name} requires {Describe(column.Type, column.Required)}, " +
                        $"found {Describe(actual.Type, actual.Required)}. Review the mapping and migration.", column.Name);
                // A deterministic text collation breaks ties by bytes, even under a linguistic locale.
                if (table.RequireDeterministicText && column.Type == "text" && !actual.Deterministic)
                    throw new PostgresSchemaValidationException(PostgresSchemaDiagnosticCodes.ColumnMismatch, table.Sql,
                        $"Column {table.Sql}.{column.Name} requires a deterministic collation for exact text equality. " +
                        $"Review the column and its indexes before migrating from {actual.Schema}.{actual.Collation}.", column.Name);
                if (column.Collation is { } collation && (actual.Collation != collation || actual.Schema != "pg_catalog"))
                    throw Failure(Diagnostic.ColumnMismatch, table.Sql, column.Name);
                if (column.DefaultNow && actual.Default != "now()")
                    throw Failure(Diagnostic.DefaultMismatch, table.Sql, column.Name);
                if (column.DefaultValue is int value)
                {
                    var literal = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var expected = value < 0 ? $"'{literal}'::integer" : literal;
                    if (actual.Default != expected) throw Failure(Diagnostic.DefaultMismatch, table.Sql, column.Name);
                }
                if (column.Identity is { } identity && actual.Identity != identity) throw Failure(Diagnostic.IdentityMismatch, table.Sql, column.Name);
            }
            if (create)
                foreach (var (name, field) in found)
                    if (field.Required && field.Default is null && field.Generated == "" && field.Identity == "" &&
                        !table.Columns.Any(c => c.Name == name))
                        throw new PostgresSchemaValidationException(PostgresSchemaDiagnosticCodes.ColumnMismatch, table.Sql,
                            $"INSERT into {table.Sql} omits required column {name}. Map it or supply a default.", name);
            if (!projection && found.Count != table.Columns.Length) throw Failure(Diagnostic.UndeclaredColumns, table.Sql);
            await reader.NextResultAsync(token).ConfigureAwait(false);
            var matched = new bool[table.Keys.Length];
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var columns = reader.GetFieldValue<string[]>(0);
                for (var i = 0; i < table.Keys.Length; i++)
                {
                    var key = table.Keys[i];
                    if (columns.Length != key.Columns.Length || !key.Columns.All(columns.Contains)
                        || key.NullsDistinct && !reader.GetBoolean(3)) continue;
                    // PostgreSQL considers every matching arbiter, even alongside an immediate key.
                    if (create && !reader.GetBoolean(4)) throw CreateKeyFailure(table, key);
                    // Admission requires the declared constraint kind. Conflict recognition also includes
                    // redundant immediate unique indexes over exactly the same columns/null semantics.
                    matched[i] |= key.Kind.Length == 0 || key.Kind == reader.GetString(1);
                    names.Add(reader.GetString(2));
                }
            }
            if (create && !matched[0]) throw CreateKeyFailure(table, table.Keys[0]);
            if (matched.Any(value => !value))
                throw Failure(scope == Scope.Creation ? Diagnostic.CreationKeyMismatch : Diagnostic.KeyMismatch, table.Sql);
            if (!projection || scope == Scope.Creation) fences.Add(table.Sql, names);
            await reader.NextResultAsync(token).ConfigureAwait(false);
            if (!table.References.IsDefaultOrEmpty)
                foreach (var reference in table.References)
                {
                    await reader.ReadAsync(token).ConfigureAwait(false);
                    if (!reader.GetBoolean(0)) throw Failure(Diagnostic.ReferenceMismatch, table.Sql, reference.DiagnosticColumn);
                    await reader.NextResultAsync(token).ConfigureAwait(false);
                }
            if (!table.Checks.IsDefaultOrEmpty)
                foreach (var check in table.Checks)
                {
                    await reader.ReadAsync(token).ConfigureAwait(false);
                    if (!reader.GetBoolean(0)) throw Failure(Diagnostic.CheckMismatch, table.Sql, check.Field);
                    await reader.NextResultAsync(token).ConfigureAwait(false);
                }
            if (!table.Indexes.IsDefaultOrEmpty)
                foreach (var index in table.Indexes)
                {
                    await reader.ReadAsync(token).ConfigureAwait(false);
                    if (!reader.GetBoolean(0))
                        throw new PostgresSchemaValidationException(PostgresSchemaDiagnosticCodes.IndexMismatch, table.Sql,
                            $"Index {index.Name} on {table.Sql} must be a valid non-unique B-tree on {index.Key} " +
                            $"with included columns [{string.Join(", ", index.Include)}]. Apply a reviewed migration.", index.Key);
                    await reader.NextResultAsync(token).ConfigureAwait(false);
                }
        }
        return new(missing, fences);

        void Add(string sql, params object[] parameters)
        {
            var command = new NpgsqlBatchCommand(sql);
            foreach (var value in parameters) command.Parameters.AddWithValue(value);
            batch.BatchCommands.Add(command);
        }
    }
    sealed class Diagnostic
    {
        Diagnostic(string code, string remedy) { Code = code; Remedy = remedy; }
        internal string Code { get; }
        internal string Remedy { get; }
        internal static readonly Diagnostic TableMissing = new(PostgresSchemaDiagnosticCodes.TableMissing, "Create the table with a reviewed migration or explicitly select CreateIfMissing for initial bootstrap.");
        internal static readonly Diagnostic ColumnMismatch = new(PostgresSchemaDiagnosticCodes.ColumnMismatch, "Migrate the column to its declared type, nullability and collation; creation does not repair existing columns.");
        internal static readonly Diagnostic DefaultMismatch = new(PostgresSchemaDiagnosticCodes.DefaultMismatch, "Restore the declared default using a reviewed migration.");
        internal static readonly Diagnostic UndeclaredColumns = new(PostgresSchemaDiagnosticCodes.UndeclaredColumns, "Reconcile extra columns with the declared mapping using a reviewed migration.");
        internal static readonly Diagnostic CreationKeyMismatch = new(PostgresSchemaDiagnosticCodes.KeyMismatch,
            "Primary-key batching requires an ordinary table with only the mapped immediate primary key, no user triggers or rules. Use LockedUpdateAndCreations for other schemas.");
        internal static readonly Diagnostic KeyMismatch = new(PostgresSchemaDiagnosticCodes.KeyMismatch, "Restore the declared immediate primary/unique key and required NULL semantics; partial or deferred keys do not qualify.");
        internal static readonly Diagnostic IdentityMismatch = new(PostgresSchemaDiagnosticCodes.IdentityMismatch, "Restore the declared generated-always identity column using a reviewed migration.");
        internal static readonly Diagnostic ReferenceMismatch = new(PostgresSchemaDiagnosticCodes.ReferenceMismatch, "Restore the validated, non-deferrable foreign key with the declared target columns and NO ACTION behavior.");
        internal static readonly Diagnostic CheckMismatch = new(PostgresSchemaDiagnosticCodes.CheckMismatch, "Restore and validate the declared CHECK predicate using a reviewed migration.");
    }

    static PostgresSchemaValidationException CreateKeyFailure(Table table, Key key) =>
        new(PostgresSchemaDiagnosticCodes.KeyMismatch, table.Sql,
            $"INSERT into {table.Sql} requires ON CONFLICT ({string.Join(", ", key.Columns)}). " +
            "Provide a valid immediate, non-partial unique index or primary key on exactly these columns " +
            "and remove any matching deferrable constraint before dispatch.");

    static string Describe(string type, bool required) => type + (required ? " NOT NULL" : " NULL");

    static PostgresSchemaValidationException Failure(Diagnostic diagnostic, string table, string? column = null) =>
        new(diagnostic.Code, table,
            $"Schema {table}{(column is null ? "" : " column " + column)} does not match the declaration ({diagnostic.Code}). {diagnostic.Remedy}", column);
}
