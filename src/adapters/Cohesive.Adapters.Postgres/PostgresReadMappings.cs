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

    /// <summary>Prepares the native rows for a typed direct-row query using the frozen mappings.</summary>
    public PostgresRelationQueryCompiledArtifact Prepare<TInput, TRow>(RelationQuery<TInput, TRow[]> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.IsDirectRowArray)
            throw new ArgumentException("Native row preparation requires a direct array result.", nameof(query));
        return Prepare(query.CompilationRequest);
    }
}

internal sealed record PostgresReadColumn(string Name, PostgresRelationQueryColumnOptions? Options);

internal sealed record PostgresReadTable(string Name, string Schema, FieldPath Identity,
    ImmutableDictionary<FieldPath, PostgresReadColumn> Columns)
{
    internal void Bind(PostgresRelationQueryStorageBindingBuilder binding, RelationQueryPlacedInput input) =>
        binding.Table(input, Name, table =>
        {
            table.Schema(Schema);
            var identity = Columns[Identity];
            table.Identity(Identity, identity.Name, identity.Options);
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
    readonly Dictionary<FieldPath, PostgresReadColumn> columns = [];
    FieldPath? identity;

    internal PostgresReadTableBuilder(ClrAuthoringShape<T> shape) => this.shape = shape;

    /// <summary>Declares the unique non-null identity, including its readable column.</summary>
    public PostgresReadTableBuilder<T> Identity<TValue>(Expression<Func<T, TValue>> field,
        PostgresRelationQueryColumnOptions? options = null, string? column = null)
    {
        if (identity is not null) throw new ArgumentException("A read table has one identity.");
        identity = Add(field, options, column);
        return this;
    }

    /// <summary>Overrides a column name or supplies domain evidence for the selected field.</summary>
    public PostgresReadTableBuilder<T> Column<TValue>(Expression<Func<T, TValue>> field,
        PostgresRelationQueryColumnOptions? options = null, string? column = null)
    {
        Add(field, options, column);
        return this;
    }

    FieldPath Add<TValue>(Expression<Func<T, TValue>> field, PostgresRelationQueryColumnOptions? options, string? name)
    {
        var path = FieldPath.Capture(field, shape.ResolveMemberPath);
        var column = PostgresRelationQueryStorageBinding.RequireIdentifier(name ?? PostgresReadTable.DefaultColumn(path), nameof(name));
        if (!columns.TryAdd(path, new(column, options)))
            throw new ArgumentException($"Duplicate read column mapping for '{path}'.");
        return path;
    }

    internal PostgresReadTable Build(string table, string schema) => new(
        PostgresRelationQueryStorageBinding.RequireIdentifier(table, nameof(table)),
        PostgresRelationQueryStorageBinding.RequireIdentifier(schema, nameof(schema)),
        identity ?? throw new ArgumentException("Declare a read table identity."), columns.ToImmutableDictionary());
}
