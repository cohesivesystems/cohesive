using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Authoring;

internal sealed record DeclaredPayload(ExecutionDefinitionDocument Document, ObjectTypeRef Type,
    ImmutableDictionary<FieldPath, Expr> Sources)
{
    // Build the projection and its inverse correspondence together. Paths are segment sequences,
    // so a serialized name containing a dot cannot accidentally refer to an adjacent nested field.
    internal EventSubstitution Bind(TransitionDefinition command)
    {
        var id = Document.Reference.DefinitionId;
        var targets = new Dictionary<Expr, Expr>();
        var pending = Sources.Keys.ToHashSet();
        var inputs = command.Input.Type as ObjectTypeRef;
        var population = Project(Type, null);
        if (pending.Count != 0)
            throw Invalid(pending.First(), "Target is absent from the serialized event contract.");
        return new(id, population, targets);

        EventMappingException Invalid(FieldPath path, string message) =>
            new(EventMappingException.Population, id, path.ToString(), message);

        Expr Project(ObjectTypeRef type, FieldPath? parent)
        {
            var arguments = ImmutableArray.CreateBuilder<Expr>(type.Fields.Length * 2);
            foreach (var field in type.Fields)
            {
                var path = parent?.Append(FieldPathSegment.ForField(field.Name)) ?? FieldPath.FromField(field.Name);
                arguments.Add(Expr.Const(field.Name));
                arguments.Add(Populate(path, field));
            }
            return new CallExpr(ExprFunctionNames.Object, arguments.MoveToImmutable(), type);
        }

        Expr Populate(FieldPath path, ObjectFieldTypeDef field)
        {
            var destination = Read(path);
            var mapped = pending.Remove(path);
            var value = mapped ? Sources[path] : destination;
            if (InputPath(value) is { } source)
            {
                var member = Resolve(inputs, source);
                var compatible = member is not null && (member with { Name = field.Name }) == field;
                // Rebuild narrower nested records from their own leaves. Never leak siblings from
                // the command or invent a non-null nested value when the whole object is optional.
                if (!mapped && field.Type is ObjectTypeRef nested &&
                    (!compatible || pending.Any(p => p.Segments.AsSpan().StartsWith(path.Segments.AsSpan()))))
                {
                    if (!RequiredSingle(field))
                        throw Invalid(path, "Nested construction needs a required single record. Map the entire member instead.");
                    return Project(nested, path);
                }
                if (!compatible)
                    throw Invalid(path, member is null
                        ? $"No readable command path '{source}'. Use Map to select a compatible expression."
                        : $"Command path '{source}' has incompatible type, cardinality, presence, nullability or annotations.");
            }
            // A repeated expression can populate several fields. Prefer the original location.
            // Constants in a payload must not rewrite unrelated business constants in the reducer.
            if (value is not (ConstantExpr or LiteralExpr) && (value == destination || !targets.ContainsKey(value)))
                targets[value] = destination;
            return value;
        }
    }

    static bool RequiredSingle(ObjectFieldTypeDef field) =>
        field is { Cardinality: FieldCardinality.Single, Presence: FieldPresence.Required, Nullability: FieldNullability.NonNullable };

    static ObjectFieldTypeDef? Resolve(ObjectTypeRef? type, FieldPath path)
    {
        for (int i = 0; i < path.Segments.Length; i++)
        {
            var segment = path.Segments[i];
            var field = type?.Fields.FirstOrDefault(f => f.Name == segment.Segment);
            if (field is null) return null;
            if (i == path.Segments.Length - 1) return field;
            type = RequiredSingle(field) ? field.Type as ObjectTypeRef : null;
        }
        return null;
    }

    internal static Expr Read(FieldPath path) => path.TryGetDirectFieldName(out var name)
        ? Expr.Param(name) : Expr.Field(TransitionBindingIds.Input, path);

    internal static FieldPath? InputPath(Expr value) => value switch
    {
        ParameterExpr parameter => FieldPath.FromField(parameter.Parameter),
        FieldExpr field when field.Binding == TransitionBindingIds.Input => field.Path,
        _ => null
    };
}

/// <summary>Replace the largest matching subtree first, without rewriting the replacement again.</summary>
internal sealed class EventSubstitution(ExecutionDefinitionId id, Expr population, Dictionary<Expr, Expr> targets)
{
    internal Expr Population { get; } = population;

    // A direct final value is a sufficient replacement for an assignment to that exact
    // path. Computed differences and ancestor/descendant matches do not establish this.
    internal bool TryRestore(UpdateTransitionNode update, out TransitionNode restored)
    {
        if (update.Operation is SetTransitionPatch or IncrementTransitionPatch &&
            targets.TryGetValue(Expr.Field(TransitionBindingIds.After, update.Path), out var source))
        {
            restored = new UpdateTransitionNode(update.Id, update.Path, new SetTransitionPatch(source));
            return true;
        }
        restored = update;
        return false;
    }

    internal TransitionNode Rewrite(TransitionNode step, FieldPath affected, Dictionary<ValueBindingId, FieldPath> locals)
    {
        Expr RewriteValue(Expr expr)
        {
            if (targets.TryGetValue(expr, out var replacement))
                return replacement;
            if (DeclaredPayload.InputPath(expr) is { } path)
            {
                // A mapped whole record also supplies every descendant via the same suffix.
                for (int n = path.Segments.Length - 1; n > 0; n--)
                {
                    var prefix = DeclaredPayload.Read(new(path.Segments[..n]));
                    if (targets.TryGetValue(prefix, out var parent) && DeclaredPayload.InputPath(parent) is { } target)
                        return DeclaredPayload.Read(new([.. target.Segments, .. path.Segments[n..]]));
                }
                throw new EventMappingException(EventMappingException.Replay, id, path.ToString(),
                    $"The update to '{affected}' requires this command path. Map it or the complete expression that uses it.");
            }
            // Trace only dependencies that survive substitution. A recorded local
            // replaces the whole calculation, including any private operands.
            if (expr is BindingExpr local)
                locals.TryAdd(local.Binding, affected);
            if (expr is FieldExpr { Binding: { } binding })
                locals.TryAdd(binding, affected);
            return expr switch
            {
                BinaryExpr b => b with { Left = RewriteValue(b.Left), Right = RewriteValue(b.Right) },
                UnaryExpr u => u with { Operand = RewriteValue(u.Operand) },
                ConditionalExpr c => c with { Test = RewriteValue(c.Test), IfTrue = RewriteValue(c.IfTrue), IfFalse = RewriteValue(c.IfFalse) },
                CallExpr c => c with { Arguments = [.. c.Arguments.Select(RewriteValue)] },
                AggregateExpr a => a with { Source = RewriteValue(a.Source), GroupBy = [.. a.GroupBy.Select(RewriteValue)] },
                BindingExpr b when b.Binding == TransitionBindingIds.Input =>
                    throw new NotSupportedException("A derived event cannot replay a whole-command read."),
                BindingExpr or FieldExpr or FieldRefExpr or ConstantExpr or LiteralExpr or CurrentItemExpr => expr,
                _ => throw new NotSupportedException($"Cannot substitute {expr.GetType().Name} in an event evolution.")
            };
        }

        TransitionPatchOperation RewritePatch(TransitionPatchOperation patch) => patch switch
        {
            SetTransitionPatch p => new SetTransitionPatch(RewriteValue(p.Value)),
            IncrementTransitionPatch p => new IncrementTransitionPatch(RewriteValue(p.Amount)),
            AppendTransitionPatch p => new AppendTransitionPatch(RewriteValue(p.Value)),
            AddToSetTransitionPatch p => new AddToSetTransitionPatch(RewriteValue(p.Value)),
            RemoveTransitionPatch => patch,
            UpsertOwnedChildTransitionPatch p => new UpsertOwnedChildTransitionPatch(p.IdentityPath, RewriteValue(p.Identity), RewriteValue(p.Value)),
            RemoveOwnedChildTransitionPatch p => new RemoveOwnedChildTransitionPatch(p.IdentityPath, RewriteValue(p.Identity)),
            _ => throw new NotSupportedException($"Cannot remap {patch.GetType().Name} in an event evolution.")
        };

        return step switch
        {
            UpdateTransitionNode update => new UpdateTransitionNode(update.Id, update.Path, RewritePatch(update.Operation)),
            LetTransitionNode local => new LetTransitionNode(local.Id, local.Binding, local.Contract, RewriteValue(local.Value)),
            _ => throw new InvalidOperationException()
        };
    }
}
