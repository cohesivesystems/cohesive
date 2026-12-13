using System.ComponentModel;
using Cohesive.Execution;
using Cohesive.Processes.IR;
using static Cohesive.Processes.Authoring.ProcessAuthoringIdentities;

namespace Cohesive.Processes.Authoring;

/// <summary>Syntax-only member of a parallel compensation group.</summary>
public sealed class CompensationBranch
{
    internal CompensationBranch() { }
}

public sealed partial class ProcessCompensationScope<TResult>
{
    /// <summary>Declare an independent request and the reversal that consumes its receipt.
    /// The stable branch name identifies both operations across retries.</summary>
    public CompensationBranch Branch<TRequest, TForward, TReceipt, TUndo>(string name,
        RequestProtocol<TRequest, TForward> protocol, TRequest input, RequestProtocol<TReceipt, TUndo> compensate)
        where TForward : notnull where TUndo : notnull => throw ProcessContext.SyntaxOnly();

    /// <summary>Issue independent requests together. All must commit before the next step.
    /// Refusal waits for every sibling and reverses only confirmed work.</summary>
    public ProcessTask Parallel(CompensationBranch[] branches, TResult onRefused, ExecutionNodeId? id = null) =>
        throw ProcessContext.SyntaxOnly();
}

public sealed partial class ProcessBuilder<TInput, TResult>
{
    public sealed partial class CompensationPlan
    {
        /// <summary>Generated descriptor retaining typed request builders only until lowering.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class BranchPlan
        {
            internal BranchPlan(string name, Func<ExecutionNodeId, ExecutionNodeId, Member> prepare) =>
                (Name, Prepare) = (name, prepare);

            internal string Name { get; }
            internal Func<ExecutionNodeId, ExecutionNodeId, Member> Prepare { get; }
        }

        internal sealed record Member(string Name, ProcessValue<bool> Committed,
            Func<ExecutionNodeId, ExecutionNodeId, ProcessValue<bool>> Undo);

        /// <summary>Validate a typed request pair before constructing either fork.</summary>
        public BranchPlan Branch<TRequest, TForward, TReceipt, TUndo>(string name,
            RequestProtocol<TRequest, TForward> protocol, ProcessValue<TRequest> input,
            RequestProtocol<TReceipt, TUndo> compensate)
            where TForward : notnull where TUndo : notnull
        {
            var result = Validate(protocol);
            var undo = Validate(compensate);
            if (result.PayloadType != typeof(TReceipt) || result.Schema.Contract != compensate.InputContract)
                throw new ArgumentException($"Compensation for '{name}' must consume its committed receipt.");
            var forwardContract = RequestProcessNode.SettlementContract(result.Schema.Contract);
            var undoContract = RequestProcessNode.SettlementContract(undo.Schema.Contract);
            return new(name, (node, join) =>
            {
                var receipt = builder.Output<TReceipt>(BindingFor(node, "receipt"), forwardContract);
                Emit(node, protocol, input, new(join, join), settled: receipt.RequireOutput());
                var required = builder.CanonicalValue<TReceipt>(
                    new CallExpr(ExprFunctionNames.RequireValue, [receipt.Value.Expression], result.Schema.Contract.Type),
                    result.Schema.Contract);
                return new(name, Present(receipt), (reverse, next) =>
                {
                    var ack = builder.Output<object>(BindingFor(reverse, "ack"), undoContract);
                    Emit(reverse, compensate, required, new(next, next), settled: ack.RequireOutput());
                    return Present(ack);
                });
            });
        }

        ProcessValue<bool> Present<T>(ProcessBinding<T> result) =>
            builder.NotEqual(result.Value, builder.CanonicalValue<T>(new ConstantExpr(ObservationValue.Null), result.Contract));

        /// <summary>Lower an independent group as one dependency level in the enclosing reverse path.</summary>
        public Action<ExecutionNodeId> Parallel(ExecutionNodeId id, BranchPlan[] branches, ProcessValue<TResult> onRefused)
        {
            if (cancelled != null)
                throw new InvalidOperationException("Parallel effects do not support receipt cancellation.");
            if (branches.Length < 2 || branches.Any(b => string.IsNullOrWhiteSpace(b.Name) || b.Name != b.Name.Trim() || b.Name.Contains('/'))
                || branches.Select(b => b.Name).Distinct(StringComparer.Ordinal).Count() != branches.Length)
                throw new ArgumentException("Parallel effects require at least two unique stable branch names.", nameof(branches));

            var refused = NodeFor(id, "refused");
            builder.Fail(refused, onRefused);
            var prior = Recover(refused);
            EnsureIntervention();
            var failed = NodeFor(scope, "intervention");
            var join = NodeFor(id, "join");
            var members = branches.OrderBy(b => b.Name, StringComparer.Ordinal)
                .Select(b => b.Prepare(Operation(id, b.Name), join)).ToArray();
            var names = members.Select(m => m.Name).ToArray();

            // The committed subset is known only after all replies. A conditional sweep
            // avoids dispatching a correction with an absent receipt.
            var partial = prior;
            foreach (var member in members)
            {
                var undo = Operation(NodeFor(id, "partial"), member.Name);
                var check = NodeFor(undo, "check");
                var ack = member.Undo(undo, check);
                Decide(check, ack, partial, failed);
                partial = Decide(NodeFor(undo, "eligible"), member.Committed, undo, partial);
            }

            graph.RegisterParallel(new((exit, next) =>
            {
                var reverse = new ExecutionNodeId($"{scope.Value}/exit/{exit.Value}/compensate/{id.Value}");
                var barrier = NodeFor(reverse, "join");
                var acknowledgements = members.Select(m => m.Undo(Operation(reverse, m.Name), barrier)).ToArray();
                var check = Decide(NodeFor(reverse, "check"), All(acknowledgements), next, failed);
                Group(reverse, names, check);
                return reverse;
            }, null), members.Length);

            return next => Group(id, names,
                Decide(NodeFor(id, "check"), All(members.Select(m => m.Committed)), next, partial));
        }

        static ExecutionNodeId Operation(ExecutionNodeId group, string name) => NodeFor(NodeFor(group, "operation"), name);

        ProcessValue<bool> All(IEnumerable<ProcessValue<bool>> values) =>
            values.Aggregate((left, right) => builder.And(left, right));

        ExecutionNodeId Decide(ExecutionNodeId id, ProcessValue<bool> condition, ExecutionNodeId yes, ExecutionNodeId no)
        {
            var pass = NodeFor(id, "confirmed");
            var fail = NodeFor(id, "refused");
            builder.Choice(id, CaseSelection.OrderedFirstMatch, BranchCompleteness.Fallback,
                [builder.ChoiceCase(pass, condition, builder.Edge(pass, "next", yes))],
                builder.Fallback(fail, builder.Edge(fail, "next", no)));
            return id;
        }

        void Group(ExecutionNodeId id, string[] names, ExecutionNodeId next)
        {
            var join = NodeFor(id, "join");
            builder.Fork(id, [.. names.Select(name =>
            {
                var branch = NodeFor(NodeFor(id, "branch"), name);
                return builder.ForkBranch(branch, builder.Edge(branch, "start", Operation(id, name)));
            })], join);
            builder.Join(join, id, new(ProcessJoinMode.All, 0, ProcessJoinFailurePolicy.FailFast,
                ProcessJoinCancellationPolicy.AwaitRemaining, ProcessJoinCompletionOrder.Unobservable,
                ProcessJoinTieBreak.BranchIdentity), builder.Edge(join, "next", next));
        }
    }
}
