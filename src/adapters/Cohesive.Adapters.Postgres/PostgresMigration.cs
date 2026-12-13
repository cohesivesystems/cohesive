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
    readonly SchemaMappingDocument mapping;
    readonly CompiledRelationQueryPlan plan;

    /// <summary>Compiles required left traversals and requires one physical presence marker per hop.</summary>
    /// <param name="mapping">Pinned mapping with text-valued projections.</param>
    /// <param name="schema">PostgreSQL schema containing the related tables.</param>
    /// <param name="tables">Table name for each related shape. Identity columns must be unique and non-null, text collation C.</param>
    /// <exception cref="InvalidOperationException">Binding or native lowering cannot preserve this contract.</exception>
    /// <exception cref="KeyNotFoundException">A table mapping is missing.</exception>
    public PostgresMigration(SchemaMappingDocument mapping, string schema, IReadOnlyDictionary<QualifiedShapeId, string> tables)
    {
        this.mapping = mapping;
        plan = mapping.Compile();
        var builder = RelationQueryPlacement.For(plan);
        const string domain = "postgres/migration/v1";
        var source = builder.Source(domain, PostgresRelationQuerySourceTargetProfile.Default, new(domain));
        builder.Place(plan.InputContract.Sources.Single(), source).FieldsBySemanticPath();
        var edges = plan.InputContract.Traversals;
        var identities = edges.ToDictionary(edge => edge.Result, edge =>
            mapping.Codomain.Graph.GetShape(edge.ResultShape).Fields.Single(f => f.Role == FieldRole.Identity).Name.Value);
        foreach (var edge in edges)
            builder.Place(edge, source).Identity(FieldPath.FromField(identities[edge.Result]), identities[edge.Result]).FieldsBySemanticPath();
        var placement = builder.Build().RequireValue();
        var storage = PostgresRelationQueryBinding.For(placement, explicitAuthority: domain).Database(new(domain));
        var text = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));
        foreach (var edge in edges)
        {
            storage.Table(placement.GetInput(edge.Input.Id), tables[edge.ResultShape], table =>
            {
                var key = identities[edge.Result];
                table.Schema(schema).ColumnsExplicitly().Identity(FieldPath.FromField(key), key, text);
                foreach (var field in edge.Fields)
                    table.Column(field.Input.Field.Path, field.Input.Field.Path.Segments[0].Segment!, text);
                foreach (var child in edges.Where(child => child.From == edge.Result))
                {
                    var path = child.Definition.SourceReference;
                    table.RelationshipReference(child.Input.Id, path, path.Segments[0].Segment!, text);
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
    }

    /// <summary>Exact native statement and physical result contract.</summary>
    public PostgresRelationQueryCompiledArtifact Artifact { get; }

    /// <summary>Resolves a bounded page within the caller's repeatable snapshot.</summary>
    /// <param name="transaction">Active repeatable-read or serializable transaction owning the root scan.</param>
    /// <param name="roots">At most 100 admitted root values.</param>
    /// <param name="cancellationToken">Cancels provider operations.</param>
    /// <returns>Keyed rows and first missing hops for the page.</returns>
    /// <exception cref="InvalidOperationException">Snapshot, identity, cardinality or result evidence is invalid.</exception>
    /// <exception cref="NpgsqlException">Database execution failed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async Task<MigrationReference> ReadAsync(NpgsqlTransaction transaction, IReadOnlyList<ObservationValue> roots,
        CancellationToken cancellationToken = default)
    {
        if (transaction.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable) || roots.Count > 100)
            throw new InvalidOperationException("A repeatable snapshot and at most 100 roots are required.");
        var execute = PostgresNpgsqlExecution.CreateTransactionExecutor(transaction.Connection!, transaction);
        var rows = ImmutableDictionary.CreateBuilder<string, ObservationValue>(StringComparer.Ordinal);
        var gaps = ImmutableArray.CreateBuilder<MigrationGap>();
        HashSet<string> seen = new(StringComparer.Ordinal);
        var parameterTypes = PostgresQueryRowsReader.ParameterTypes(Artifact);
        var types = Artifact.ResultFields.Select(_ => PostgresRelationQueryScalarType.Text)
            .Concat(Artifact.PresenceBindings.Select(_ => PostgresRelationQueryScalarType.Boolean))
            .Append(PostgresRelationQueryScalarType.Text).ToImmutableArray();
        foreach (var root in roots)
        {
            var admitted = Observation.Create(mapping.Codomain, root).Value;
            var key = admitted.GetProperty(mapping.SourceIdentity.Value).String!;
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) throw new InvalidOperationException("Invalid root identity.");
            var supplied = Artifact.SuppliedFields.ToDictionary(f => f.Input, f => admitted.GetProperty(f.Field.Path.Segments[0].Segment!));
            var statement = Artifact.Bind(supplied, new Dictionary<QueryParameterId, ObservationValue>());
            var result = await execute(new(statement.Text,
                [.. statement.Parameters.Select((p, index) => new PostgresNpgsqlParameter(p.Value ?? DBNull.Value, parameterTypes[index], false))],
                types, MaximumResultBytes: 1024 * 1024, MaximumRows: 1), cancellationToken).ConfigureAwait(false);
            var row = result.Rows.Single();
            if (!Equals(row[^1], key)) throw new InvalidOperationException("Native relation key differs from supplied root.");
            var missing = Artifact.PresenceBindings.Where((_, i) => row[Artifact.ResultFields.Length + i] is not true)
                .Select(p => p.Binding).ToHashSet();
            if (missing.Count != 0)
            {
                foreach (var edge in plan.InputContract.Traversals.Where(e => missing.Contains(e.Result) && !missing.Contains(e.From)))
                    gaps.Add(new(key, edge.Definition.Id, null));
                continue;
            }
            var values = new Dictionary<string, ObservationValue>(StringComparer.Ordinal);
            for (var i = 0; i < Artifact.ResultFields.Length; i++)
                values.Add(Artifact.ResultFields[i].Field.Path.Segments[0].Segment!, ObservationValue.FromString((string)row[i]!));
            rows.Add(key, Observation.Create(mapping.Domain, ObservationValue.FromObject(values)).Value);
        }
        return new(rows.ToImmutable(), gaps.ToImmutable());
    }
}
