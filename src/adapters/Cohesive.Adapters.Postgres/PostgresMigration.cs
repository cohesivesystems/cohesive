using Cohesive.Storage.Materialization;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.IR;
using System.Collections.Immutable;
using System.Data;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Migrations;
using Cohesive.Relations.Physical;
using Cohesive.Relations.Realization;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Native text-only pullback over supplied roots and ordinal PostgreSQL tables with semantic column names.</summary>
public sealed class PostgresMigration
{
    const string Collation = "C";
    readonly PostgresCatalogSchema catalog;
    readonly string[] resultNames;
    readonly string[] suppliedNames;
    readonly PostgresRelationQueryScalarType?[] parameterTypes;
    readonly ImmutableArray<PostgresRelationQueryScalarType> resultTypes;
    readonly SchemaMappingDocument mapping;
    readonly CompiledRelationQueryPlan plan;

    /// <summary>Compiles required left traversals and requires one physical presence marker per hop.</summary>
    /// <param name="mapping">Pinned mapping with text-valued projections.</param>
    /// <param name="schema">PostgreSQL schema containing the related tables.</param>
    /// <param name="tables">Table name for each related shape. Bound columns require non-null C-collated text and identities require immediate uniqueness.</param>
    /// <exception cref="InvalidOperationException">Binding or native lowering cannot preserve this contract.</exception>
    /// <exception cref="KeyNotFoundException">A table mapping is missing.</exception>
    public PostgresMigration(SchemaMappingDocument mapping, string schema, IReadOnlyDictionary<QualifiedShapeId, string> tables)
    {
        this.mapping = mapping;
        plan = mapping.Compile();
        var builder = RelationQueryPlacement.For(plan);
        const string domain = "postgres/migration/v1";
        var source = builder.Source(domain, PostgresRelationQuerySourceTargetProfile.Default, new(domain));
        builder.Place(plan.InputContract.Sources[0], source).FieldsBySemanticPath();
        var edges = plan.InputContract.Traversals;
        var identities = edges.ToDictionary(edge => edge.Result, edge =>
            mapping.Codomain.Graph.GetShape(edge.ResultShape).Fields.Single(f => f.Role == FieldRole.Identity).Name.Value);
        foreach (var edge in edges)
            builder.Place(edge, source).Identity(FieldPath.FromField(identities[edge.Result]), identities[edge.Result]).FieldsBySemanticPath();
        var placement = builder.Build().RequireValue();
        var storage = PostgresRelationQueryBinding.For(placement, explicitAuthority: domain).Database(new(domain));
        var text = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new(Collation, PostgresRelationQueryTextEqualitySemantics.Ordinal));
        foreach (var edge in edges)
        {
            storage.Table(placement.GetInput(edge.Input.Id), tables[edge.ResultShape], table =>
            {
                var key = identities[edge.Result];
                table.Schema(schema).ColumnsExplicitly().Identity(FieldPath.FromField(key), key, text);
                foreach (var field in edge.Fields)
                    table.Column(field.Input.Field.Path, DirectColumn(field.Input.Field.Path), text);
                foreach (var child in edges.Where(child => child.From == edge.Result))
                {
                    var path = child.Definition.SourceReference;
                    table.RelationshipReference(child.Input.Id, path, DirectColumn(path), text);
                }
            });
        }
        var feasibility = RelationQueryRealizationCompiler.Compile(plan, PostgresRelationQueryTargetProfile.Default,
            PostgresRelationQueryTargetProfile.Policy, RelationQueryResultObservability.NotRequested);
        var result = new PostgresRelationQueryCompiler().Compile(new RelationQueryBoundRealizationRequest(plan, feasibility,
            placement.Placement), storage.Build().RequireValue());
        if (!result.IsSuccessful) throw new InvalidOperationException(string.Join(", ", result.Diagnostics));
        Artifact = result.Artifacts.Single();
        if (Artifact.ResultFields.Any(f => f.Encoding != PostgresRelationQueryValueEncoding.Text)
            || Artifact.SuppliedFields.Any(f => f.Encoding != PostgresRelationQueryValueEncoding.Text)
            || Artifact.RelationKey?.Encoding != PostgresRelationQueryValueEncoding.Text
            || edges.Any(edge => !Artifact.PresenceBindings.Any(p => p.Binding == edge.Result)))
            throw new InvalidOperationException("Migration requires text fields, a text key and complete traversal markers.");
        suppliedNames = [.. Artifact.SuppliedFields.Select(f => DirectColumn(f.Field.Path))];
        resultNames = [.. Artifact.ResultFields.Select(f => DirectColumn(f.Field.Path))];
        parameterTypes = PostgresQueryRowsReader.ParameterTypes(Artifact);
        resultTypes = Artifact.ResultFields.Select(_ => PostgresRelationQueryScalarType.Text)
            .Concat(Artifact.PresenceBindings.Select(_ => PostgresRelationQueryScalarType.Boolean))
            .Append(PostgresRelationQueryScalarType.Text).ToImmutableArray();
        catalog = new([.. Artifact.StorageBinding.Tables.Select(Projection)]);
    }

    internal static string DirectColumn(FieldPath path) => path.TryGetDirectFieldName(out var name)
        ? name : throw new InvalidOperationException($"PostgreSQL migrations require a direct column for '{path}'.");

    static PostgresCatalogSchema.Table Projection(PostgresRelationQueryTableBinding table)
    {
        static string Quote(string name) => PostgresSqlDialect.Identifier(name).ToSql(PostgresSqlDialect.Instance);
        var key = table.Identity!.ColumnName;
        var columns = table.Fields.Select(f => f.ColumnName)
            .Concat(table.RelationshipReferences.Select(r => r.ColumnName)).Prepend(key).Distinct(StringComparer.Ordinal);
        return new($"{Quote(table.SchemaName)}.{Quote(table.TableName)}",
            [.. columns.Select(name => new PostgresCatalogSchema.Column(name, "text", Required: true, Collation: Collation))],
            [new([key])]);
    }

    /// <summary>Exact native statement and physical result contract.</summary>
    public PostgresRelationQueryCompiledArtifact Artifact { get; }

    /// <summary>Resolves a bounded page within the caller's repeatable snapshot.</summary>
    /// <remarks>Checks bound columns and immediate unique keys in one catalog batch, then sends one
    /// batch of independent statements. Deeper missing references remain internal to SQL.</remarks>
    /// <param name="transaction">Active repeatable-read or serializable transaction owning the root scan.</param>
    /// <param name="roots">At most 100 admitted root values.</param>
    /// <param name="cancellationToken">Cancels provider operations.</param>
    /// <returns>Keyed rows and first missing hops for the page.</returns>
    /// <exception cref="InvalidOperationException">Snapshot, identity, cardinality or result evidence is invalid.</exception>
    /// <exception cref="PostgresSchemaValidationException">A table, bound column or identity constraint is incompatible.</exception>
    /// <exception cref="NpgsqlException">Database execution failed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async Task<MigrationReference> ReadAsync(NpgsqlTransaction transaction, IReadOnlyList<ObservationValue> roots,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (transaction.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable) || roots.Count > MigrationTransferLimits.DefaultPageSize)
            throw new InvalidOperationException($"A repeatable snapshot and at most {MigrationTransferLimits.DefaultPageSize} roots are required.");
        if (transaction.Connection is null) throw new InvalidOperationException("An active transaction is required.");
        if (roots.Count == 0) return new(ImmutableDictionary<string, ObservationValue>.Empty, []);
        await using var batch = new NpgsqlBatch(transaction.Connection, transaction);
        var page = new List<(string Key, ObservationValue Root)>(roots.Count);
        var rows = ImmutableDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
        var gaps = ImmutableArray.CreateBuilder<MigrationGap>();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var admitted = Observation.Create(mapping.Codomain, root).Value;
            var key = admitted.GetProperty(mapping.SourceIdentity.Value).String!;
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) throw new InvalidOperationException("Invalid root identity.");
            page.Add((key, admitted));
            var supplied = Artifact.SuppliedFields.Select((field, i) => (field.Input, Value: admitted.GetProperty(suppliedNames[i])))
                .ToDictionary(pair => pair.Input, pair => pair.Value);
            var statement = Artifact.Bind(supplied, ImmutableDictionary<QueryParameterId, ObservationValue>.Empty);
            var command = new NpgsqlBatchCommand(statement.Text);
            PostgresNpgsqlExecution.BindParameters(command.Parameters,
                [.. statement.Parameters.Select((p, index) => new PostgresNpgsqlParameter(p.Value ?? DBNull.Value, parameterTypes[index], false))],
                resultTypes, permitTemporalValues: false);
            batch.BatchCommands.Add(command);
        }

        await catalog.ValidateProjectionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await using var reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        const int maximumRowBytes = 1024 * 1024;
        for (var index = 0; index < page.Count; index++)
        {
            var (key, admitted) = page[index];
            if ((index > 0 && !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                || reader.FieldCount != resultTypes.Length || !await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException($"Missing or malformed PostgreSQL result for root '{key}'.");
            var row = await PostgresNpgsqlExecution.ReadRawRowAsync(reader, resultTypes, new(maximumRowBytes), cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException($"Multiple rows for root '{key}'. Check related identity uniqueness.");
            if (!Equals(row[^1], key)) throw new InvalidOperationException("Native relation key differs from supplied root.");
            var missing = Artifact.PresenceBindings.Where((_, i) => row[Artifact.ResultFields.Length + i] is not true)
                .Select(p => p.Binding).ToHashSet();
            if (missing.Count != 0)
            {
                foreach (var edge in plan.InputContract.Traversals.Where(e => missing.Contains(e.Result) && !missing.Contains(e.From)))
                {
                    var reference = edge.From == plan.InputContract.Sources[0].Binding
                        ? admitted.GetProperty(DirectColumn(edge.Definition.SourceReference)).String : null;
                    gaps.Add(new(key, edge.Definition.Id, reference));
                }
                continue;
            }
            var values = new Dictionary<string, ObservationValue>(StringComparer.Ordinal);
            for (var i = 0; i < Artifact.ResultFields.Length; i++)
            {
                if (row[i] is not string value)
                    throw new InvalidOperationException($"Expected non-null text for '{resultNames[i]}' at root '{key}'.");
                values.Add(resultNames[i], ObservationValue.FromString(value));
            }
            rows.Add(key, Observation.Create(mapping.Domain, ObservationValue.FromObject(values)).Value);
        }
        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Unexpected additional PostgreSQL result for migration page.");
        return new(rows.ToImmutable(), gaps.ToImmutable());
    }
}
