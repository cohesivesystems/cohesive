using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Cohesive.Adapters.Sql;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage;
using Cohesive.Transitions.Compilation;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    static ProcessOperationResult CreationConflict(ExecutionNodeId node) =>
        ProcessOperationResult.Failed(new("processes.atomic.conflict", DiagnosticSeverity.Error,
            "The subject already exists in the admitted partition.", node.Value));

    sealed record Creation(PostgresEntityRepository.LocalCreation Writer, CompiledTransitionPlan Plan);
    sealed record Step(InvokeTransitionProcessNode Node, Creation Creation);

    sealed partial class Participants
    {
        // Bound query size separately from the PostgreSQL parameter limit.
        const int MaxBatchLength = 16;
        readonly Dictionary<ExecutionDefinitionReference, Creation> creations = [];
        readonly Dictionary<ExecutionNodeId, CreationBatch> batches = [];

        // Only the original process input is immutable across these edges. Never speculate
        // across a condition, read, update, receipt, different key or dependent input.
        internal void PrepareBatches(CompiledProcessPlan plan)
        {
            HashSet<ExecutionNodeId> assigned = [];
            foreach (var first in plan.Definition.Nodes.OfType<InvokeTransitionProcessNode>())
            {
                if (first.Input is not BindingExpr input || input.Binding != ProcessBindingIds.Input
                    || first.Subject is not FieldExpr field || field.Binding is { } source && source != input.Binding)
                    continue;
                List<Step> steps = [];
                HashSet<SqlQualifiedTable> tables = [];
                var parameters = 0;
                for (var node = first; node is not null && steps.Count < MaxBatchLength;
                     node = plan.GetNode(node.Continuation.Edge.Target) as InvokeTransitionProcessNode)
                {
                    if (assigned.Contains(node.Id) || node.Receipt is not null || node.ReturnRejection
                        || node.Subject != first.Subject || node.Input != input
                        || node.Continuation.Output?.Binding == input.Binding
                        || !creations.TryGetValue(node.Transition, out var creation)
                        || creation.Plan.Definition.Input != plan.Definition.Input
                        || !tables.Add(creation.Writer.Mapping.Table)
                        || (parameters += creation.Writer.Mapping.Fields.Length) > ushort.MaxValue)
                        break;
                    steps.Add(new(node, creation));
                }
                if (steps.Count < 2) continue;
                batches.Add(first.Id, new([.. steps]));
                foreach (var step in steps) assigned.Add(step.Node.Id);
            }
        }
    }

    // Each INSERT consumes its predecessor's RETURNING row. A lost identity fence
    // yields an empty source for every successor, even under concurrent creation.
    sealed class CreationBatch(Step[] steps)
    {
        internal Step[] Steps { get; } = steps;
        readonly PostgresCommandPool commands = new(BuildSql(steps));

        static string BuildSql(Step[] steps)
        {
            var dialect = PostgresSqlDialect.Instance;
            var writes = new List<string>();
            var counts = new List<string>();
            var slot = 0;
            foreach (var step in steps)
            {
                var mapping = step.Creation.Writer.Mapping;
                var columns = mapping.Fields.Select(field => field.Column.ToSql(dialect))
                    .Append(mapping.VersionColumn.ToSql(dialect));
                var values = mapping.Fields.Select(_ => "$" + ++slot).Append("0::bigint");
                var keys = new[] { mapping.PartitionField, mapping.IdentityField }.Distinct()
                    .Select(name => mapping.FieldByName[name].Column.ToSql(dialect));
                var index = writes.Count;
                var source = index == 0 ? "" : $" FROM w{index - 1}";
                writes.Add($"w{index} AS (INSERT INTO {mapping.Table.ToSql(dialect)} ({string.Join(", ", columns)}) " +
                    $"SELECT {string.Join(", ", values)}{source} WHERE TRUE " +
                    $"ON CONFLICT ({string.Join(", ", keys)}) DO NOTHING RETURNING 1)");
                counts.Add($"(SELECT count(*) FROM w{index})");
            }
            return $"WITH {string.Join(", ", writes)} SELECT {string.Join(" + ", counts)}";
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<BatchResults?> ExecuteAsync(Session session, OperationContext context,
            string partition, string id, ProcessTransitionInvocation invocation,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize)
        {
            var command = commands.Take();
            var results = new ProcessOperationResult[Steps.Length];
            try
            {
                var offset = 0;
                for (var i = 0; i < Steps.Length; i++)
                {
                    var (node, creation) = Steps[i];
                    try
                    {
                        var (decision, candidate) = await creation.Writer.PrepareAsync(context, partition, id,
                            creation.Plan, invocation.Input, invocation.Activation, authorize).ConfigureAwait(false);
                        if (candidate is null)
                        {
                            command.Dispose();
                            return null;
                        }
                        creation.Writer.Bind(command.Parameters, offset, candidate);
                        offset += creation.Writer.Mapping.Fields.Length;
                        results[i] = ProjectAtomicTransition(decision, true, false, node.Id.Value);
                    }
                    catch (Exception error) when (i > 0 && error is not OperationCanceledException)
                    {
                        // Execute the prefix ordinarily so an earlier conflict still wins.
                        // Never retry a failed authorization or report it against the first node.
                        command.Dispose();
                        session.DeferredFault = (node.Id, ExceptionDispatchInfo.Capture(error));
                        return null;
                    }
                }
                command.Connection = session.Transaction.Connection;
                command.Transaction = session.Transaction;
                if (await command.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false) is not long count
                    || count < 0 || count > Steps.Length)
                    throw new InvalidOperationException("Invalid atomic creation prefix.");
                commands.Return(command);
                return new(this, invocation, id, results, (int)count);
            }
            catch
            {
                command.Dispose();
                throw;
            }
        }
    }

    // The reducer still visits and validates every operation. Do not publish a
    // success for the conflicting node or let an undelivered prefix commit.
    sealed class BatchResults(CreationBatch batch, ProcessTransitionInvocation first, string id,
        ProcessOperationResult[] results, int completed)
    {
        int index;

        internal ProcessOperationResult Take(Session session, ProcessTransitionInvocation invocation, string subject)
        {
            var node = batch.Steps[index].Node;
            if (node.Id != invocation.Node || node.Transition != invocation.Definition || subject != id
                || invocation.Token != first.Token || invocation.Occurrence != first.Occurrence + index
                || invocation.Activation != first.Activation || invocation.Continuation != first.Continuation
                || invocation.Input != first.Input || invocation.ReturnRejection)
                throw new InvalidOperationException("Unexpected transition in atomic creation batch.");
            if (index == completed)
                return CreationConflict(node.Id);
            var result = results[index++];
            if (index == results.Length) session.Pending = null;
            return result;
        }
    }
}
