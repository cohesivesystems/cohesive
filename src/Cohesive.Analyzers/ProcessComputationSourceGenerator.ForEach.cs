using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cohesive.Analyzers;

public sealed partial class ProcessComputationSourceGenerator
{
    sealed record ArrayStep(ILocalSymbol? Item, ImmutableArray<ActionFlow> Actions);

    sealed record ArraySequence(FlowIdentity Identity, IPropertyReferenceOperation Array,
        int Maximum, ImmutableArray<ArrayStep> Steps, SourceReference Source, SyntaxNode Syntax)
        : FlowStatement(Identity, Source, Syntax);

    sealed partial class FlowParser
    {
        bool TryParseForEachSequence(AttributeData attribute, SyntaxList<StatementSyntax> statements, out FlowBlock block)
        {
            block = null!;
            var first = statements.OfType<ForEachStatementSyntax>().First();
            if (!attribute.NamedArguments.Any(pair => pair.Key == "AtomicIsolation" && pair.Value.Value is > 0)
                || method.ReturnType is not INamedTypeSymbol { TypeArguments.Length: 1 } result
                || result.TypeArguments[0].SpecialType != SpecialType.System_Boolean
                || attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "MaxForEachItems").Value.Value
                    is not int maximum || maximum is < 1 or > 16)
                return StatementFailure(first, "foreach requires an atomic [Process] returning bool with MaxForEachItems between 1 and 16");

            if (statements.Last() is not ReturnStatementSyntax terminal)
                return StatementFailure(first, "an atomic foreach sequence must end with a return");
            var sequence = NextIdentity("foreach", []);
            IPropertyReferenceOperation? collection = null;
            var steps = ImmutableArray.CreateBuilder<ArrayStep>();
            foreach (var statement in statements.Take(statements.Count - 1))
            {
                ILocalSymbol? item = null;
                var body = new SyntaxList<StatementSyntax>(statement);
                if (statement is ForEachStatementSyntax loop)
                {
                    if (!loop.AwaitKeyword.IsKind(SyntaxKind.None)
                        || semanticModel.GetOperation(loop.Expression) is not IPropertyReferenceOperation
                        {
                            Type: IArrayTypeSymbol { Rank: 1, ElementType: var element },
                            Instance: IParameterReferenceOperation root
                        } array
                        || !SymbolEqualityComparer.Default.Equals(root.Parameter, inputParameter)
                        || semanticModel.GetDeclaredSymbol(loop) is not ILocalSymbol local
                        || !SymbolEqualityComparer.Default.Equals(local.Type, element)
                        || collection != null && !SymbolEqualityComparer.Default.Equals(array.Property, collection.Property))
                        return StatementFailure(loop, "iterate the same one-dimensional input array property with its exact item type");
                    collection ??= array;
                    item = local;
                    body = loop.Statement is BlockSyntax braces ? braces.Statements : new(loop.Statement);
                }

                if (body.Count == 0)
                    return StatementFailure(statement, "an atomic foreach must contain a transition");
                var actions = ImmutableArray.CreateBuilder<ActionFlow>(body.Count);
                foreach (var step in body)
                {
                    if (step is not ExpressionStatementSyntax expression
                        || !TryGetAwaitedContextInvocation(expression, out var call)
                        || call.TargetMethod.Name != "Transition"
                        || Argument(call, "id") is { IsImplicit: false }
                        || Argument(call, "input") is null
                        || Argument(call, "onRejection") is { Value.ConstantValue.Value: not 0 })
                        return StatementFailure(step, "use awaited Transition statements with input, inferred IDs and abort-on-rejection in an atomic foreach sequence");
                    if (!TryParseExpression(expression, [sequence.PathSegment], out var flow)
                        || flow is not ActionFlow action)
                        return false;
                    actions.Add(action);
                }
                steps.Add(new(item, actions.MoveToImmutable()));
            }

            if (!TryParse(new SyntaxList<StatementSyntax>(terminal), [], out var end))
                return false;
            var sequenceFlow = new ArraySequence(sequence, collection!, maximum, steps.ToImmutable(), SourceLocation(first), first);
            block = new([sequenceFlow, .. end.Statements]);
            return true;
        }
    }

    sealed partial class DefinitionEmitter
    {
        ILocalSymbol? iteration;

        // Build one branch per admitted length during definition setup. No user code or host
        // loop runs inside the transaction. Direct continuation edges retain batching eligibility.
        bool TryEmitArraySequence(ArraySequence sequence, string successor)
        {
            if (!TryEmitValue(sequence.Array, sequence.Array.Type!, sequence.Source, out var items))
                return false;
            var source = SourceArguments(sequence.Source, method.Name);
            var id = sequence.Identity.Variable;
            builderStatements.Add($"var __items = {items}.Expression;");
            builderStatements.Add($"global::Cohesive.Processes.Authoring.AtomicArrayExpansion.MatchLength(__builder, {id}, __items, {sequence.Maximum.ToString(CultureInfo.InvariantCulture)}, (__length, __branch) =>");
            builderStatements.Add("{");
            builderStatements.Add($"    var __next = {successor};");
            foreach (var step in sequence.Steps.Reverse())
            {
                iteration = step.Item;
                if (iteration != null)
                    builderStatements.Add("    for (int __index = __length - 1; __index >= 0; --__index) {");
                foreach (var action in step.Actions.Reverse())
                {
                    var role = Literal(action.Identity.PathSegment);
                    var ordinal = iteration == null ? "" : ", __index";
                    builderStatements.Add($"    var {action.Identity.Variable} = global::Cohesive.Processes.Authoring.ProcessAuthoringIdentities.NodeFor(__branch, {role}{ordinal});");
                    if (!TryEmitAction(action, "__next"))
                        return false;
                    builderStatements.Add($"    __next = {action.Identity.Variable};");
                }
                if (iteration != null)
                    builderStatements.Add("    }");
                iteration = null;
            }
            builderStatements.Add("    return __next;");
            builderStatements.Add($"}}, {source});");
            return true;
        }
    }
}
