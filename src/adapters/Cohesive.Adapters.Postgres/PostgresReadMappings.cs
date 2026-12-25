using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Cohesive.Authoring;
using Cohesive.Model;
using Cohesive.Relations.Authoring;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceBindings
{
    readonly Dictionary<QualifiedShapeId, PostgresReadTable> readTables = [];

    internal PostgresReadTable ReadMapping(QualifiedShapeId shape) =>
        readTables.TryGetValue(shape, out var table) ? table :
            throw new InvalidOperationException($"No PostgreSQL read mapping for '{shape}'.");

    /// <summary>Maps a read table using the default CLR shape and snake_case physical column conventions.</summary>
    public PostgresPersistenceBindings ReadTable<T>(string table,
        Action<PostgresReadTableBuilder<T>> configure, string schema = "public") where T : notnull =>
        ReadTable(new ClrAuthoringContext().Shape<T>(), table, configure, schema);

    /// <summary>Maps a read-only relation source. Top-level fields default to snake_case in public.</summary>
    public PostgresPersistenceBindings ReadTable<T>(ClrAuthoringShape<T> shape, string table,
        Action<PostgresReadTableBuilder<T>> configure, string schema = "public") where T : notnull
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(configure);
        return state.Edit(() =>
        {
            if (Tables.ContainsKey(shape.Id) || readTables.ContainsKey(shape.Id))
                throw new ArgumentException($"A PostgreSQL mapping already exists for '{shape.Id}'.");
            var builder = new PostgresReadTableBuilder<T>(shape);
            configure(builder);
            readTables.Add(shape.Id, builder.Build(table, schema));
            return this;
        });
    }

    /// <summary>Groups read-only tables under local conventions. Use Table&lt;T&gt;().Identity(...) for each key.</summary>
    /// <remarks>Conventions apply only inside this callback. A failed group registers no tables.</remarks>
    public PostgresPersistenceBindings ReadTables(Action<PostgresReadTables> configure, string schema = "public")
    {
        ArgumentNullException.ThrowIfNull(configure);
        return state.Edit(() =>
        {
            var tables = new PostgresReadTables(schema);
            configure(tables);
            var pending = tables.Build();
            foreach (var id in pending.Keys)
                if (Tables.ContainsKey(id) || readTables.ContainsKey(id))
                    throw new ArgumentException($"A PostgreSQL mapping already exists for '{id}'.");
            foreach (var item in pending)
                readTables.Add(item.Key, item.Value);
            return this;
        });
    }

    /// <summary>Prepares the native rows for a typed direct-row query using the frozen mappings.</summary>
    public PostgresRelationQueryCompiledArtifact Prepare<TInput, TRow>(RelationQuery<TInput, TRow[]> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.IsDirectRowArray)
            throw new ArgumentException("Native row preparation requires a direct array result.", nameof(query));
        return Prepare(query.CompilationRequest);
    }
}

/// <summary>Local defaults for a group of PostgreSQL read tables. No schema or table is created.</summary>
public sealed class PostgresReadTables
{
    readonly string schema;
    readonly Dictionary<QualifiedShapeId, Func<PostgresReadTable>> pending = [];
    PostgresRelationQueryTextSemantics? text;

    internal PostgresReadTables(string schema) =>
        this.schema = PostgresRelationQueryStorageBinding.RequireIdentifier(schema, nameof(schema));

    /// <summary>Use C collation for ordinal text equality throughout this group. This does not assert ordinal ordering.</summary>
    public void UseOrdinalTextEquality() =>
        text = new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal);

    /// <summary>Map a read source, defaulting table and column names to snake_case. Declare the key with Identity.</summary>
    public PostgresReadTableBuilder<T> Table<T>(string? table = null, string? schema = null) where T : notnull
    {
        var shape = new ClrAuthoringContext().Shape<T>();
        var builder = new PostgresReadTableBuilder<T>(shape);
        var name = table ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(typeof(T).Name);
        if (!pending.TryAdd(shape.Id, () => builder.Build(name, schema ?? this.schema, text)))
            throw new ArgumentException($"A PostgreSQL mapping already exists for '{shape.Id}'.");
        return builder;
    }

    internal Dictionary<QualifiedShapeId, PostgresReadTable> Build() =>
        pending.ToDictionary(item => item.Key, item => item.Value());
}

internal sealed record PostgresReadColumn(string Name, PostgresRelationQueryColumnOptions? Options);

internal sealed record PostgresReadTable(string Name, string Schema, ImmutableArray<FieldPath> Key,
    ImmutableDictionary<FieldPath, PostgresReadColumn> Columns)
{
    internal void Bind(PostgresRelationQueryStorageBindingBuilder binding, RelationQueryPlacedInput input) =>
        binding.Table(input, Name, table =>
        {
            table.Schema(Schema);
            if (Key.Length == 1)
            {
                var identity = Columns[Key[0]];
                table.Identity(Key[0], identity.Name, identity.Options);
            }
            else
                table.CompositeKey([.. Key.Select(path => Columns[path].Name)]);
            foreach (var field in input.Fields)
            {
                var path = field.Input.Field.Path;
                if (Columns.TryGetValue(path, out var column))
                    table.Column(path, column.Name, column.Options);
                else
                    table.Column(path, DefaultColumn(path));
            }
        });

    internal static string DefaultColumn(FieldPath path) =>
        path.Segments.Length == 1 && path.Segments[0].TryGetFieldIdentity(out var name)
            ? JsonNamingPolicy.SnakeCaseLower.ConvertName(name)
            : throw new ArgumentException($"Provide a PostgreSQL column name for nested path '{path}'.");
}

/// <summary>Declares identity, column overrides and semantic evidence once for a read table or view.</summary>
public sealed class PostgresReadTableBuilder<T> where T : notnull
{
    readonly ClrAuthoringShape<T> shape;
    readonly Dictionary<FieldPath, (string? Name, PostgresRelationQueryColumnOptions? Options)> columns = [];
    ImmutableArray<FieldPath> key;
    PostgresRelationQueryColumnOptions? keyDefaults;
    string? keyColumn;

    internal PostgresReadTableBuilder(ClrAuthoringShape<T> shape) => this.shape = shape;

    /// <summary>Declare one identity whose PostgreSQL ordering is exact, stable and unique for paging.</summary>
    /// <remarks>This asserts storage capabilities. It does not create or inspect an index.</remarks>
    public PostgresReadTableBuilder<T> OrderedIdentity<TValue>(Expression<Func<T, TValue>> field, string? column = null) =>
        Identity(field, new(ordering: PostgresRelationQueryOrderingCapability.Exact |
            PostgresRelationQueryOrderingCapability.StableUnique), column);

    /// <summary>Declares a single or composite key. Column may independently configure each key field.</summary>
    public PostgresReadTableBuilder<T> Identity<TValue>(Expression<Func<T, TValue>> field,
        PostgresRelationQueryColumnOptions? options = null, string? column = null)
    {
        if (!key.IsDefault) throw new ArgumentException("A read table has one identity.");
        var paths = shape.KeyFields(field);
        if (paths.Length > 1 && (column is not null ||
            options?.Ordering.HasFlag(PostgresRelationQueryOrderingCapability.StableUnique) == true))
            throw new ArgumentException("Use Column for a component override. Only the complete tuple is unique.", nameof(field));
        if (column is not null)
            keyColumn = PostgresRelationQueryStorageBinding.RequireIdentifier(column, nameof(column));
        key = paths;
        keyDefaults = options;
        return this;
    }

    /// <summary>Overrides a column name or supplies domain evidence for the selected field.</summary>
    public PostgresReadTableBuilder<T> Column<TValue>(Expression<Func<T, TValue>> field,
        PostgresRelationQueryColumnOptions? options = null, string? column = null)
    {
        var path = FieldPath.Capture(field, shape.ResolveMemberPath);
        if (column is not null)
            column = PostgresRelationQueryStorageBinding.RequireIdentifier(column, nameof(column));
        if (!columns.TryAdd(path, new(column, options)))
            throw new ArgumentException($"Duplicate read column mapping for '{path}'.");
        return this;
    }

    internal PostgresReadTable Build(string table, string schema, PostgresRelationQueryTextSemantics? text = null)
    {
        if (key.IsDefault) throw new ArgumentException("Declare a read table identity.");
        var effective = ImmutableDictionary.CreateBuilder<FieldPath, PostgresReadColumn>();
        foreach (var path in columns.Keys.Union(key))
        {
            columns.TryGetValue(path, out var mapped);
            var identity = key.Contains(path);
            if (identity && key.Length == 1)
            {
                if (mapped.Name is not null && keyColumn is not null && mapped.Name != keyColumn)
                    throw new ArgumentException($"Conflicting Identity and Column names for '{path}'.");
                if (mapped.Options is not null && keyDefaults is not null && mapped.Options != keyDefaults)
                    throw new ArgumentException($"Conflicting Identity and Column options for '{path}'.");
            }
            effective[path] = new(mapped.Name ?? (identity ? keyColumn : null) ?? PostgresReadTable.DefaultColumn(path),
                mapped.Options ?? (identity ? keyDefaults : null));
        }
        if (text is not null)
        {
            var defaults = new PostgresRelationQueryColumnOptions(textSemantics: text);
            foreach (var field in shape.Document.Graph.GetShape(shape.Id.ShapeId).Fields)
            {
                if (field.Type is not ScalarTypeRef { Kind: ScalarTypeKind.String }) continue;
                var path = FieldPath.FromField(field.Name.Value);
                if (!effective.TryGetValue(path, out var mapped))
                    effective[path] = new(PostgresReadTable.DefaultColumn(path), defaults);
                else
                    effective[path] = mapped with { Options = mapped.Options?.WithTextDefault(text) ?? defaults };
            }
        }
        if (key.Select(path => effective[path].Name).Distinct(StringComparer.Ordinal).Count() != key.Length)
            throw new ArgumentException("Composite key fields must select distinct PostgreSQL columns.");
        return new(PostgresRelationQueryStorageBinding.RequireIdentifier(table, nameof(table)),
            PostgresRelationQueryStorageBinding.RequireIdentifier(schema, nameof(schema)), key, effective.ToImmutable());
    }
}
