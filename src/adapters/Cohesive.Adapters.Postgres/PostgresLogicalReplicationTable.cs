using System.Linq.Expressions;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Physical;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresLogicalReplicationMaterializationChangeSource
{
    /// <summary>Compile and preflight a whole-table pgoutput feed with a typed string identity.
    /// The runtime authority identifies the logical source. Use a stable authority per table.
    /// The feed borrows the runtime pool and opens replication sessions only for individual operations.</summary>
    /// <typeparam name="T">The complete row image required by the consumer.</typeparam>
    /// <param name="runtime">Database and session factories for the dedicated slot.</param>
    /// <param name="binding">Publication, slot incarnation and replica identity requirements.</param>
    /// <param name="schema">Physical schema containing the source table.</param>
    /// <param name="table">Physical table name.</param>
    /// <param name="identity">Non-null string observation identity on the row.</param>
    /// <param name="configure">Map columns and declare the identity column and its ordering evidence.</param>
    /// <param name="positionAuthenticationKey">Stable secret copied by the source for position authentication.</param>
    /// <param name="reads">Baseline read limits. Defaults to the adapter's standard source policy.</param>
    /// <param name="policy">Transaction, retry and settlement policy. Defaults to the standard replication policy.</param>
    /// <param name="cancellationToken">Cancels native preflight.</param>
    /// <returns>The retained feed and baseline reader for this exact physical placement.</returns>
    /// <exception cref="ArgumentException">Invalid mapping, runtime, key or source configuration.</exception>
    /// <exception cref="InvalidOperationException">The row or placement cannot compile or replication is unavailable.</exception>
    /// <exception cref="PostgresLogicalReplicationException">The deployment cannot satisfy the feed contract.</exception>
    /// <exception cref="OperationCanceledException">Preflight was cancelled.</exception>
    public static ValueTask<PostgresLogicalReplicationMaterializationChangeSource> CreateTableAsync<T>(
        PostgresNpgsqlRuntimeBinding runtime, PostgresLogicalReplicationBinding binding,
        string schema, string table, Expression<Func<T, string>> identity,
        Action<PostgresRelationQueryTableBindingBuilder<T>> configure, ReadOnlyMemory<byte> positionAuthenticationKey,
        PostgresRelationQuerySourcePolicy? reads = null, PostgresLogicalReplicationSourcePolicy? policy = null,
        CancellationToken cancellationToken = default) where T : class
    {
        var (reader, compiled) = CompileTable(runtime, schema, table, identity, configure,
            reads ?? PostgresRelationQuerySourcePolicy.Default);
        return CreateAsync(reader, compiled.Placement.Bindings.Single(), runtime, binding, positionAuthenticationKey,
            policy: policy, cancellationToken: cancellationToken);
    }

    internal static (PostgresRelationQuerySourceReader Reader, CompiledRelationQueryPhysicalPlan Plan)
        CompileTable<T>(PostgresNpgsqlRuntimeBinding runtime, string schema, string table,
            Expression<Func<T, string>> identity, Action<PostgresRelationQueryTableBindingBuilder<T>> configure,
            PostgresRelationQuerySourcePolicy reads) where T : class
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(configure);
        var author = RelationQuery.Expression();
        var shape = author.Clr.Shape<T>();
        var input = author.Source(shape);
        var query = author.BuildQuery(new(runtime.Authority), new(table), author.Rows(input, id: "rows"));
        var compilation = RelationQueryStaticCompiler.Compile(new(query.CreateDocument(), author.ShapeDocuments));
        var plan = compilation.Plan ?? throw new InvalidOperationException(string.Join(Environment.NewLine, compilation.Diagnostics));
        var placement = RelationQueryPlacement.For(plan);
        var source = placement.Source(runtime.Authority, PostgresRelationQuerySourceTargetProfile.Default,
            limits: new(maximumBatchSize: reads.MaximumBatchKeys, maximumBufferedRows: reads.MaximumRowsPerRead,
                maximumFanOut: reads.MaximumRowsPerRead, maximumConcurrency: 1));
        var placed = placement.PlaceSource(source, shape).Identity(identity).FieldsBySemanticPath();
        var authored = placement.Build().RequireValue();
        var storage = PostgresRelationQueryBinding.For(authored, explicitAuthority: runtime.Authority)
            .Database(runtime.Database).Table(authored.GetInput(placed), table, mapping =>
            {
                mapping.Schema(schema).ColumnsExplicitly();
                configure(mapping);
            }).Build().RequireValue();
        var physical = RelationQueryPhysicalPlanner.Compile(plan, RelationQueryInMemoryInterpreter.Default.Realize(plan),
            authored.Placement, new(id: new(runtime.Authority), conventionSetVersion: authored.Placement.ConventionSetVersion,
                maximumBatchSize: reads.MaximumBatchKeys, maximumBufferedRows: reads.MaximumRowsPerRead,
                maximumLocalRows: reads.MaximumRowsPerRead, maximumFanOut: reads.MaximumRowsPerRead,
                maximumReferenceKeysPerObservation: reads.MaximumRowsPerRead, maximumConcurrency: 1));
        var compiled = physical.Plan ?? throw new InvalidOperationException(string.Join(Environment.NewLine, physical.Diagnostics));
        var reader = new PostgresRelationQuerySourceReader(plan, compiled, source.Id, storage,
            runtime.DataSource, runtime, reads);
        return (reader, compiled);
    }
}
