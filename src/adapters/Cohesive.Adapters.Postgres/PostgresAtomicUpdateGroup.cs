using System.Runtime.ExceptionServices;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.IR;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    sealed partial class Participants
    {
        const int MaxUpdateGroup = 16;
        Dictionary<ExecutionNodeId, UpdateGroup>? groups;

        // The first transition must actually apply before taking any additional locks.
        // Batch only direct repeats whose subjects and inputs are immutable projections.
        void PrepareUpdateGroups(CompiledProcessPlan plan)
        {
            HashSet<ExecutionNodeId> assigned = [];
            foreach (var first in InContinuationOrder(plan))
            {
                if (assigned.Contains(first.Id) || creations.ContainsKey(first.Transition)
                    || first.Receipt is not null || first.ReturnRejection
                    || first.Continuation.Output?.Binding == ProcessBindingIds.Input)
                    continue;
                List<InvokeTransitionProcessNode> tail = [];
                var next = first.Continuation.Edge.Target;
                while (tail.Count < MaxUpdateGroup && plan.GetNode(next) is InvokeTransitionProcessNode node
                    && node.Id != first.Id && !assigned.Contains(node.Id) && node.Transition == first.Transition
                    && node.Receipt is null && !node.ReturnRejection
                    && node.Continuation.Output?.Binding != ProcessBindingIds.Input
                    && InputField(node.Subject) && InputField(node.Input))
                {
                    tail.Add(node);
                    assigned.Add(node.Id);
                    next = node.Continuation.Edge.Target;
                }
                // Two exchanges replace one per remaining transition.
                if (tail.Count > 2)
                    (groups ??= []).Add(first.Id, new(plan, [.. tail]));
            }
        }
    }

    sealed class UpdateGroup(CompiledProcessPlan process, InvokeTransitionProcessNode[] nodes)
    {
        readonly PostgresIdlePool<NpgsqlBatch> locks = new();
        readonly PostgresIdlePool<NpgsqlBatch> writes = new();

        internal Arguments[]? Project(PortableValue? input, CompiledTransitionPlan plan,
            ProcessTransitionInvocation invocation, string id)
        {
            if (input?.Value is not { } root) return null;
            var args = new Arguments[nodes.Length];
            for (var i = 0; i < nodes.Length; i++)
            {
                if (!Arguments.TryProject(root, nodes[i], plan, process, out args[i]) || args[i].Id.Contains('\0'))
                    return null;
                for (var j = 0; j < i; j++)
                    if (args[j].Id == args[i].Id) return null;
            }
            return args[0].Id == id && args[0].Input == invocation.Input ? args : null;
        }

        // Separate ordered statements retain the ordinary row locks and xmin fences.
        // The predecessor is confirmed before any prefetched snapshot is consumed.
        internal async ValueTask<EntitySnapshot?[]> LockAsync(Session session, LockedUpdate prior,
            string partition, Arguments[] args, CancellationToken token)
        {
            var repository = prior.Repository;
            var batch = locks.Take() ?? Create(repository, true);
            var rows = new EntitySnapshot?[nodes.Length];
            try
            {
                batch.Connection = session.LockedReadTransaction.Connection;
                batch.Transaction = session.LockedReadTransaction;
                repository.BindLocalReplace(batch.BatchCommands[0].Parameters, prior.Write);
                for (var i = 0; i < args.Length; i++)
                    repository.BindLocalLock(batch.BatchCommands[i + 1].Parameters, args[i].Id, partition);
                await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
                await ConfirmAsync(reader, token).ConfigureAwait(false);
                session.Update = null;
                for (var i = 0; i < rows.Length; i++)
                {
                    if (!await reader.NextResultAsync(token).ConfigureAwait(false))
                        throw new InvalidOperationException("Missing atomic lock result.");
                    if (await reader.ReadAsync(token).ConfigureAwait(false))
                        rows[i] = repository.ReadSnapshot(reader, null);
                }
            }
            catch
            {
                batch.Dispose();
                throw;
            }
            Release(locks, batch, repository, true);
            return rows;
        }

        internal async ValueTask<BatchResults?> PrepareAsync(Session session, OperationContext context,
            ProcessTransitionInvocation invocation, Arguments[] args, EntitySnapshot?[] rows,
            PostgresEntityRepository repository, CompiledTransitionPlan plan, string partition,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize)
        {
            var results = new ProcessOperationResult[nodes.Length];
            var batch = writes.Take() ?? Create(repository, false);
            LockedUpdate? last = null;
            var confirmed = 0;
            var step = 0;
            var reusable = false;
            try
            {
                for (; step < nodes.Length; step++)
                {
                    var i = step;
                    var arg = args[i];
                    if (rows[i] is not { } row || row.Entity.EntityId.Value != arg.Id || row.PartitionKey != partition)
                        return null;
                    var applied = await repository.PrepareLocalAsync(session.LockedReadTransaction, context, partition,
                        arg.Id, plan, arg.Input, invocation.Activation, authorize, locked: row).ConfigureAwait(false);
                    if (applied is not { Write: { } write, Decision.Kind: TransitionDecisionKind.Applied } result)
                        return null;
                    results[i] = ProjectAtomicTransition(result.Decision, false, false, nodes[i].Id.Value);
                    if (i == nodes.Length - 1)
                        last = new(nodes[i].Id, repository, write);
                    else
                        repository.BindLocalReplace(batch.BatchCommands[i].Parameters, write);
                }

                var tx = session.RequireCommit();
                batch.Connection = tx.Connection;
                batch.Transaction = tx;
                var token = context.CancellationToken;
                await using (var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    for (; confirmed < nodes.Length - 1; confirmed++)
                    {
                        if (confirmed > 0 && !await reader.NextResultAsync(token).ConfigureAwait(false))
                            throw new InvalidOperationException("Missing atomic update result.");
                        await ConfirmAsync(reader, token).ConfigureAwait(false);
                    }
                    if (await reader.NextResultAsync(token).ConfigureAwait(false))
                        throw new InvalidOperationException("Extra atomic update result.");
                }
                reusable = true;
            }
            catch (Exception error) when (step > 0 && step < nodes.Length
                && error is not OperationCanceledException and not OutOfMemoryException)
            {
                // Replay the preceding nodes normally. Never retry a failed authorization.
                session.DeferredFault = (nodes[step].Id, ExceptionDispatchInfo.Capture(error));
                return null;
            }
            catch (Exception error) when (confirmed > 0 && error is not OperationCanceledException and not OutOfMemoryException)
            {
                // Replay confirmed results up to the precise failed operation. Never retry SQL.
                return new(nodes, invocation, args[0].Id, args, results, confirmed, fault: ExceptionDispatchInfo.Capture(error));
            }
            finally
            {
                if (!reusable) batch.Dispose();
            }
            Release(writes, batch, repository, false);
            return new(nodes, invocation, args[0].Id, args, results, results.Length, last);
        }

        static async ValueTask ConfirmAsync(NpgsqlDataReader reader, CancellationToken token)
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.IsDBNull(0))
                throw new ObservationConcurrencyConflictException("Locked atomic update lost its version fence.");
            _ = reader.GetFieldValue<uint>(0);
        }

        NpgsqlBatch Create(PostgresEntityRepository repository, bool locking)
        {
            var batch = new NpgsqlBatch { EnableErrorBarriers = false };
            for (var i = 0; i < (locking ? nodes.Length + 1 : nodes.Length - 1); i++)
                batch.BatchCommands.Add(new(locking && i != 0 ? repository.LocalLockSql : repository.LocalReplace.Text));
            return batch;
        }

        static void Release(PostgresIdlePool<NpgsqlBatch> pool, NpgsqlBatch batch,
            PostgresEntityRepository repository, bool locking)
        {
            batch.Transaction = null;
            batch.Connection = null;
            for (var i = 0; i < batch.BatchCommands.Count; i++)
            {
                var command = batch.BatchCommands[i];
                for (var j = 0; j < command.Parameters.Count; j++)
                    command.Parameters[j].Value = null;
                command.CommandText = locking && i != 0 ? repository.LocalLockSql : repository.LocalReplace.Text;
            }
            pool.Return(batch);
        }
    }
}
