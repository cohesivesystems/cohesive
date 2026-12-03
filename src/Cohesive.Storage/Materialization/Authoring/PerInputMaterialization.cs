using Cohesive.Relations.Model;
using System.Linq.Expressions;
using Cohesive.Authoring;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Storage.Materialization;

/// <summary>Identifies which source snapshot a lookup must resolve.</summary>
public enum MaterializationImageSide { Before, After }

/// <summary>Declares one independently replaceable complete query result per input. Explicit routes
/// certify that a source image can affect only the returned key. Resolve lookups at the image's cut.</summary>
public sealed class PerInputMaterialization<TInput, TResult> where TInput : notnull
{
    internal delegate ValueTask<TInput> RouteImage(object image, MaterializationImageSide side, CancellationToken ct);
    readonly Dictionary<QualifiedShapeId, RouteImage> routes = [];
    readonly Dictionary<QualifiedShapeId, FieldPath> keyFields = [];
    readonly Dictionary<(QualifiedShapeId, QualifiedShapeId), PerInputJoinKey> joins = [];
    readonly HashSet<QualifiedShapeId> sources;
    readonly string fingerprint;
    readonly RelationQuery<TInput, TResult> query;

    internal PerInputMaterialization(MaterializationId id, RelationQuery<TInput, TResult> query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value);
        Id = id;
        this.query = query ?? throw new ArgumentNullException(nameof(query));
        var compiled = RelationQueryStaticCompiler.Compile(query.CompilationRequest);
        if (!compiled.IsSuccessful)
            throw new ArgumentException(string.Join("; ", compiled.Diagnostics), nameof(query));
        var plan = compiled.Plan!;
        fingerprint = plan.Provenance.DefinitionFingerprint.Value;
        if (!plan.InputContract.Traversals.IsEmpty || !plan.InputContract.Expansions.IsEmpty
            || !plan.InputContract.TemporalCapabilities.IsEmpty)
            throw new NotSupportedException("Per-input publication requires ordinary source dependencies without traversal, expansion or temporal acquisition.");
        var nodes = plan.Definition.Body.Nodes;
        sources = plan.InputContract.Sources.Select(s => s.Shape).ToHashSet();
        foreach (var group in plan.InputContract.Sources.GroupBy(s => s.Shape))
        {
            // Derive only an obligatory equality on the sole use of a uniquely occurring source.
            if (group.Count() != 1) continue;
            var source = group.Single();
            var uses = nodes.Where(n => n.Inputs.Contains(source.Node)).ToArray();
            if (uses is not [FilterQueryNode filter]) continue;
            var path = InputField(filter.Predicate, source.Binding, query.Parameter.Value);
            if (path is null) continue;
            keyFields.Add(source.Shape, path.Value);
            var decode = ObservationMaterializer.PrepareJsonValue<TInput>();
            routes.Add(source.Shape, (row, _, _) =>
            {
                if (!ObservationValue.FromObject(row).TryGetField(path.Value, out var value) || value.Kind is ObservationValueKind.Null or ObservationValueKind.Undefined)
                    throw new InvalidOperationException($"Missing publication key '{path}' on '{source.Shape}'.");
                return ValueTask.FromResult(decode(value) ?? throw new InvalidOperationException("Null publication key."));
            });
        }

        // A leaf with any other use could affect a page without passing through this equality.
        foreach (var leaf in plan.InputContract.Sources)
        {
            if (plan.InputContract.Sources.Count(s => s.Shape == leaf.Shape) != 1) continue;
            var uses = nodes.Where(n => n.Inputs.Contains(leaf.Node)).ToArray();
            if (uses is not [JoinQueryNode { Kind: JoinKind.Inner } join]
                || !join.TryGetEquijoin(out var left, out var right)) continue;
            var child = left.Binding == leaf.Binding ? left : right;
            var parent = ReferenceEquals(child, left) ? right : left;
            if (child.Binding != leaf.Binding) continue;
            foreach (var owner in plan.InputContract.Sources.Where(s => s.Binding == parent.Binding))
            {
                if (!keyFields.TryGetValue(owner.Shape, out var key)
                    || !key.TryGetDirectFieldName(out var page)
                    || !parent.Path.TryGetDirectFieldName(out var parentId)
                    || !child.Path.TryGetDirectFieldName(out var foreign)) continue;
                var ownerFilter = nodes.OfType<FilterQueryNode>().Single(n => n.Inputs.Contains(owner.Node));
                var other = join.Left == leaf.Node ? join.Right : join.Left;
                if (other == ownerFilter.Id) joins.Add((leaf.Shape, owner.Shape), new(foreign, parentId, page));
            }
        }
    }

    /// <summary>Logical publication identity, scoped to its host-selected generation.</summary>
    public MaterializationId Id { get; }

    static FieldPath? InputField(Expr predicate, ValueBindingId binding, string parameter) => predicate switch
    {
        BinaryExpr { Operator: BinaryOperator.And } b => InputField(b.Left, binding, parameter) ?? InputField(b.Right, binding, parameter),
        BinaryExpr { Operator: BinaryOperator.Eq, Left: FieldExpr f, Right: ParameterExpr p }
            when f.Binding == binding && p.Parameter == parameter => f.Path,
        BinaryExpr { Operator: BinaryOperator.Eq, Right: FieldExpr f, Left: ParameterExpr p }
            when f.Binding == binding && p.Parameter == parameter => f.Path,
        _ => null
    };

    /// <summary>Declare the owning input field once for typed image routing and physical change capture.</summary>
    public PerInputMaterialization<TInput, TResult> Route<TSource>(Expression<Func<TSource, TInput>> key)
        where TSource : class
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Body is not MemberExpression member || member.Expression != key.Parameters[0])
            throw new ArgumentException("A stored key route must select one direct member.", nameof(key));
        var read = key.Compile();
        Route<TSource>((row, _, _) => ValueTask.FromResult(read(row)));
        keyFields.Add(PublicationSource<TSource>.Shape, FieldPath.FromField(member.Member.Name));
        return this;
    }

    /// <summary>Bind the query, generation target and baseline keys for a controlled index.</summary>
    public PerInputIndexBinding<TInput, TResult> PrepareIndex(IRelationQueryReader<TInput, TResult> reader,
        Func<CancellationToken, IAsyncEnumerable<TInput>> inputs, IPerInputIndexTarget<TInput, TResult> target)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(target);
        ValidateReader(reader, requireImageRoutes: false);
        return new(Id, fingerprint, reader, inputs, target, new(keyFields), new(sources), new(joins));
    }

    /// <summary>Register a typed route for a convention-mapped query source whose input key cannot be inferred.</summary>
    public PerInputMaterialization<TInput, TResult> Route<TSource>(
        Func<TSource, MaterializationImageSide, CancellationToken, ValueTask<TInput>> resolve) where TSource : class
    {
        ArgumentNullException.ThrowIfNull(resolve);
        var shape = PublicationSource<TSource>.Shape;
        if (!sources.Contains(shape) || !routes.TryAdd(shape, (row, side, ct) => resolve((TSource)row, side, ct)))
            throw new ArgumentException($"Unknown or already routed publication source '{shape}'.", nameof(resolve));
        return this;
    }

    /// <summary>Validate complete route coverage, bind the exact reader, baseline keys and whole-value target replacement.</summary>
    public PreparedPerInputMaterialization<TInput, TResult> Prepare(IRelationQueryReader<TInput, TResult> reader,
        Func<CancellationToken, IAsyncEnumerable<TInput>> enumerate,
        Func<TInput, TResult, CancellationToken, Task> replace)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(enumerate);
        ArgumentNullException.ThrowIfNull(replace);
        ValidateReader(reader);
        return new(new(routes), reader, enumerate, replace);
    }

    void ValidateReader(IRelationQueryReader<TInput, TResult> reader, bool requireImageRoutes = true)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (!ReferenceEquals(reader.Definition, query))
            throw new ArgumentException("Publication requires the reader prepared from its declared query.", nameof(reader));
        if (!requireImageRoutes) return;
        var missing = sources.Except(routes.Keys).OrderBy(s => s.ToString(), StringComparer.Ordinal).ToArray();
        if (missing.Length != 0)
            throw new InvalidOperationException($"Missing publication routes: {string.Join(", ", missing)}.");
    }
}

internal static class PublicationSource<T> where T : class
{
    internal static readonly QualifiedShapeId Shape = new ClrAuthoringContext().Shape<T>().Id;
}

/// <summary>Generation-local recomputation. The host serializes publication, supplies a consistent baseline and
/// complete change images, and advances its checkpoint only after all replacements succeed. Replacements must be idempotent.</summary>
public sealed class PreparedPerInputMaterialization<TInput, TResult> where TInput : notnull
{
    readonly Dictionary<QualifiedShapeId, PerInputMaterialization<TInput, TResult>.RouteImage> routes;
    readonly IRelationQueryReader<TInput, TResult> reader;
    readonly Func<CancellationToken, IAsyncEnumerable<TInput>> enumerate;
    readonly Func<TInput, TResult, CancellationToken, Task> replace;

    internal PreparedPerInputMaterialization(Dictionary<QualifiedShapeId, PerInputMaterialization<TInput, TResult>.RouteImage> routes,
        IRelationQueryReader<TInput, TResult> reader, Func<CancellationToken, IAsyncEnumerable<TInput>> enumerate,
        Func<TInput, TResult, CancellationToken, Task> replace) =>
        (this.routes, this.reader, this.enumerate, this.replace) = (routes, reader, enumerate, replace);

    /// <summary>Populate an empty target generation from the host's complete input enumeration.</summary>
    public async Task RebuildAsync(CancellationToken ct = default)
    {
        await foreach (var key in enumerate(ct).WithCancellation(ct).ConfigureAwait(false))
            await RefreshAsync(key, ct).ConfigureAwait(false);
    }

    /// <summary>Refresh the affected keys of a complete create, move/update or delete. Equal keys are read once.</summary>
    public async Task ApplyAsync<TSource>(TSource? before, TSource? after, CancellationToken ct = default) where TSource : class
    {
        ct.ThrowIfCancellationRequested();
        if (before is null && after is null) throw new ArgumentException("At least one complete source image is required.");
        if (!routes.TryGetValue(PublicationSource<TSource>.Shape, out var route))
            throw new ArgumentException($"Unknown publication source '{typeof(TSource)}'.");
        var keys = new List<TInput>(2);
        if (before is not null) keys.Add(await route(before, MaterializationImageSide.Before, ct).ConfigureAwait(false));
        if (after is not null)
        {
            var key = await route(after, MaterializationImageSide.After, ct).ConfigureAwait(false);
            if (!keys.Contains(key)) keys.Add(key);
        }
        foreach (var key in keys) await RefreshAsync(key, ct).ConfigureAwait(false);
    }

    async Task RefreshAsync(TInput key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ct.ThrowIfCancellationRequested();
        var value = await reader.ReadAsync(key, ct).ConfigureAwait(false);
        await replace(key, value, ct).ConfigureAwait(false);
    }
}
