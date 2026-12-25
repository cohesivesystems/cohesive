using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.Authoring;

/// <summary>Declare one or two text columns partitioning an effective-dated input.</summary>
public sealed class ChildLookup<R, C, T> where R : notnull where C : notnull where T : class
{
    internal RootedChildren<R, C> Children { get; }
    internal (string Source, string Target)[] Keys { get; }

    internal ChildLookup(RootedChildren<R, C> children, params (string, string)[] keys)
        => (Children, Keys) = (children, keys);

    /// <summary>Add a partition equality. A missing key preserves the child without a match.</summary>
    public ChildLookup<R, C, T> On(Expression<Func<C, string?>> key, Expression<Func<T, string>> column)
    {
        var target = RootedOperation.Member(column);
        if (Keys.Length == 2 || Keys.Any(k => k.Target == target))
            throw new ArgumentException("Use one or two distinct history columns.");
        return new(Children, [.. Keys, (RootedOperation.Member(key), target)]);
    }
}

/// <summary>Second equality in a composite lookup already scoped to a child collection.</summary>
public sealed class ChildComposite<R, C, T, A>
    where R : notnull where C : class where T : class where A : class
{
    readonly RootedChildren<R, C> children;
    readonly CompositeLookup<R, T, A> first;
    internal ChildComposite(RootedChildren<R, C> children, CompositeLookup<R, T, A> first)
        => (this.children, this.first) = (children, first);

    /// <summary>Join a child or its reference and correlate by the collection identity.</summary>
    public RootedBinding<R, T> On<B>(RelationQueryExpressionBoundNode<B> source,
        Expression<Func<B, string?>> key, Expression<Func<T, string>> column) where B : class =>
        first.On(source, key, column).For(children);
}

/// <summary>Child-scoped composite and effective-dated relationships.</summary>
public static class RootedChildLookups
{
    /// <summary>Start a composite lookup with a key from the root or a root reference.</summary>
    public static ChildComposite<R, C, T, A> On<R, C, T, A>(this ChildLookup<R, C, T> lookup,
        RelationQueryExpressionBoundNode<A> source, Expression<Func<A, string?>> key,
        Expression<Func<T, string>> column) where R : notnull where C : class where T : class where A : class
    {
        if (lookup.Keys.Length != 0) throw new ArgumentException("Finish the temporal lookup with AsOf.");
        return new(lookup.Children, lookup.Children.Branch.Optional<T>().On(source, key, column));
    }

    /// <summary>Choose the latest unique start at or before the child's instant. Both times
    /// use the same Int64 units. A null instant or absent predecessor yields no match.</summary>
    /// <remarks>Refresh distinct owners from each supplied start inclusive to the next
    /// start exclusive in its current partition. Inspect the compiled relation with InspectAsOf().</remarks>
    public static RootedBinding<R, T> AsOf<R, C, T>(this ChildLookup<R, C, T> lookup,
        Expression<Func<C, long?>> instant, Expression<Func<T, long>> start)
        where R : notnull where C : class where T : class
    {
        return Bind(lookup, instant, start, null);
    }

    /// <summary>Check the exclusive end only after selecting the latest start. A null end
    /// is open. An expired version produces a gap even if an older version was open.</summary>
    /// <remarks>For an unchanged partition and start, including a rename, refresh owners in
    /// the union of both validity windows. Either null end keeps the union open. Inserts,
    /// deletes and moves include gaps after expiration. Each image is bounded by the next
    /// start in its current partition, exclusively. Masked owners still refresh.
    /// Use InspectAsOf() to see the fields and owner rules on the compiled relation.</remarks>
    public static RootedBinding<R, T> AsOf<R, C, T>(this ChildLookup<R, C, T> lookup,
        Expression<Func<C, long?>> instant, Expression<Func<T, long>> start,
        Expression<Func<T, long?>> expiresAt) where R : notnull where C : class where T : class
    {
        ArgumentNullException.ThrowIfNull(expiresAt);
        var body = expiresAt.Body is UnaryExpression { NodeType: ExpressionType.Convert } cast &&
            cast.Operand.Type == typeof(long) ? cast.Operand : expiresAt.Body;
        return Bind(lookup, instant, start, RootedOperation.Member(Expression.Lambda(body, expiresAt.Parameters)));
    }

    static RootedBinding<R, T> Bind<R, C, T>(ChildLookup<R, C, T> lookup,
        Expression<Func<C, long?>> instant, Expression<Func<T, long>> start, string? end)
        where R : notnull where C : class where T : class
    {
        if (lookup.Keys.Length == 0) throw new ArgumentException("Specify a history partition with On.");
        var children = lookup.Children;
        var id = ProjectionBindings.ChildIdentity(children.Binding);
        var body = instant.Body is UnaryExpression { NodeType: ExpressionType.Convert } cast &&
            cast.Operand.Type == typeof(long) ? cast.Operand : instant.Body;
        var at = RootedOperation.Member(Expression.Lambda(body, instant.Parameters));
        var from = RootedOperation.Member(start);
        var result = children.Branch.Optional<C, T>(children, Expression.Lambda<Func<C, object?>>(id.Body, id.Parameters));
        children.Branch.Operations.Add(new TemporalJoin<C, T>(children.Binding.Structural.Id,
            lookup.Keys.Select(k => k.Source).ToArray(), lookup.Keys.Select(k => k.Target).ToArray(),
            at, from, result.Binding.Structural.Id, end));
        return result;
    }
}

internal sealed record TemporalJoin<C, T>(ValueBindingId Child, string[] Keys, string[] Columns,
    string Instant, string Start, ValueBindingId Result,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? End) : RootedOperation, ITemporalLookup where C : class where T : class
{
    AsOfRelationship ITemporalLookup.Inspect() =>
        new(typeof(C), typeof(T), Keys, Columns, Instant, Start, End);

    internal override ValueBindingId? Scope => Child;
    internal override void Lower<R>(RootedJoinCompiler<R> compiler) => compiler.Temporal(this);
}

internal readonly record struct HistoryKey(string First, string? Second, long At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? End = null)
{
    // Removing or inserting a start changes which predecessor can win even in an expired gap.
    // Only a stable start and partition allow clipping to the union of the two validity windows.
    internal static HistoryKey[] Windows(object? before, object? after, Func<object, HistoryKey> version)
    {
        if (before == null || after == null)
            return [version((before ?? after)!) with { End = null }];
        var old = version(before);
        var next = version(after);
        if (old.First != next.First || old.Second != next.Second || old.At != next.At)
            return [old with { End = null }, next with { End = null }];
        return [old with { End = old.End is long a && next.End is long b ? Math.Max(a, b) : null }];
    }
}

internal sealed record History<C, T>(TemporalJoin<C, T> Join, Func<C, HistoryKey?> Request, Func<T, HistoryKey> Version)
    where C : class where T : class;

internal delegate Task<Dictionary<HistoryKey, T>> ReadHistory<R, T>(
    IRootedInputPage<R> page, HashSet<(R Root, HistoryKey Key)> requests) where R : class where T : class;

internal sealed partial class RootedJoinCompiler<R>
{
    internal void Temporal<C, T>(TemporalJoin<C, T> join) where C : class where T : class
    {
        if (!Retained(join.Result)) throw new ArgumentException("Project a field from the history lookup.");
        var edge = Edge(join.Child, root.Binding, RelationshipTraversalDirection.Inverse);
        var identity = Identity<C>(edge.SourceShape).Compile();
        var keys = join.Keys.Select(k => Property<C, string?>(k).Compile()).ToArray();
        var columns = join.Columns.Select(k => Property<T, string>(k).Compile()).ToArray();
        var row = Expression.Parameter(typeof(C));
        var instant = Expression.Lambda<Func<C, long?>>(
            Expression.Convert(Expression.Property(row, join.Instant), typeof(long?)), row).Compile();
        var start = Property<T, long>(join.Start).Compile();

        HistoryKey? Request(C child)
        {
            if (instant(child) is not long at || keys[0](child) is not string first) return null;
            if (keys.Length == 1) return new(first, null, at);
            return keys[1](child) is string second ? new(first, second, at) : null;
        }
        Func<T, long?>? end = null;
        if (join.End != null)
        {
            var v = Expression.Parameter(typeof(T));
            end = Expression.Lambda<Func<T, long?>>(
                Expression.Convert(Expression.Property(v, join.End), typeof(long?)), v).Compile();
        }
        HistoryKey Version(T version) => new(columns[0](version),
            columns.Length == 2 ? columns[1](version) : null, start(version), end?.Invoke(version));

        Graph.HistoryMatches(Children<C>(join.Child), RootKey, identity, new History<C, T>(join, Request, Version));
    }
}

public sealed partial class RootedInputs<TRoot>
{
    internal void HistoryMatches<C, T>(Source<C, string> children, Func<TRoot, string> owner,
        Func<C, string> identity, History<C, T> history) where C : class where T : class
    {
        if (typeof(T) == typeof(TRoot) || nodes.Any(n => n.Type == typeof(T)))
            throw new ArgumentException($"Duplicate history source {typeof(T)}.");
        var path = Root.Children(children, owner, (_, c) => c);
        var node = new HistoryNode<C, T>(children, path, identity, history);
        node.Parents.Add(path.Producer);
        nodes.Add(node);
        node.Output = new(this, node);
        SupplyMatches(node.Output);
    }

    sealed class HistoryNode<C, T>(Source<C, string> children, Path<C> path, Func<C, string> identity,
        History<C, T> history) : Node(typeof(T), false) where C : class where T : class
    {
        internal Path<ChildMatch<T>> Output = null!;

        internal override Func<State, Task> Compile(IRootedInputBinder<TRoot> binder)
        {
            var read = binder.BindHistory(history, children);
            return async state =>
            {
                var rows = path.Rows(state);
                HashSet<(TRoot, HistoryKey)> requests = [];
                foreach (var (root, child) in rows)
                    if (history.Request(child) is { } key) requests.Add((root, key));
                var winners = await read(state.Page, requests);
                List<(TRoot, ChildMatch<T>)> matches = [];
                foreach (var (root, child) in rows)
                    if (history.Request(child) is { } key && winners.TryGetValue(key, out var winner))
                        matches.Add((root, new(identity(child), winner)));
                state.Rows.Add(Output, matches);
            };
        }
    }
}
