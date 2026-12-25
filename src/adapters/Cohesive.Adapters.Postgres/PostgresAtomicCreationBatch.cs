using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Cohesive.Adapters.Sql;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Expressions;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.Execution;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    static ProcessOperationResult CreationConflict(ExecutionNodeId node) =>
        ProcessOperationResult.Failed(new("processes.atomic.conflict", DiagnosticSeverity.Error,
            "The subject already exists in the admitted partition.", node.Value));

    sealed record Creation(PostgresEntityRepository.LocalCreation Writer, CompiledTransitionPlan Plan);
    sealed record Step(InvokeTransitionProcessNode Node, Creation Creation);

    // Keep dependent SQL chains short. Ordered inserts are separate statements,
    // so one dispatch can cover two groups without growing the SQL dependency chain.
    const int MaxCreationChain = 16;
    const int MaxOrderedCreations = 2 * MaxCreationChain;

    sealed partial class Participants
    {
        readonly Dictionary<ExecutionDefinitionReference, Creation> creations = [];
        readonly Dictionary<ExecutionNodeId, CreationBatch> batches = [];

        readonly Dictionary<ExecutionNodeId, CreationBatch> beforeProjectedBatch = [];

        readonly Dictionary<ExecutionNodeId, ExecutionNodeId> pipelinedEdges = [];
        bool PipelineUpdates => writeMode is PostgresAtomicWriteMode.PipelinedLockedUpdates
            or PostgresAtomicWriteMode.PipelinedPrimaryKeyWrites or PostgresAtomicWriteMode.BatchedIndependentUpdates;
        bool ValidateCreationKeys => PipelineUpdates || writeMode == PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations;

        static bool InputField(Expr expression) =>
            InputProjection.TryBind(expression, out _);

        // Canonical node order is by opaque ID. Start at each direct transition chain's
        // head so a later creation cannot claim the suffix before its predecessor.
        // Non-transition nodes separate chains. Visit a shared suffix only once.
        static IEnumerable<InvokeTransitionProcessNode> InContinuationOrder(CompiledProcessPlan plan)
        {
            var calls = plan.Definition.Nodes.OfType<InvokeTransitionProcessNode>();
            var targets = calls.Select(node => node.Continuation.Edge.Target).ToHashSet();
            HashSet<ExecutionNodeId> seen = [];
            foreach (var head in calls)
            {
                if (targets.Contains(head.Id)) continue;
                for (var node = head; node is not null && seen.Add(node.Id);
                     node = plan.GetNode(node.Continuation.Edge.Target) as InvokeTransitionProcessNode)
                    yield return node;
            }
        }

        // Only the original process input is immutable across these edges. Never speculate
        // across a condition, read, update, receipt, or dependent input.
        internal void PrepareBatches(CompiledProcessPlan plan)
        {
            if (writeMode == PostgresAtomicWriteMode.BatchedIndependentUpdates && guarded is null)
                PrepareUpdateGroups(plan);
            var orderedStarts = writeMode is PostgresAtomicWriteMode.PipelinedPrimaryKeyWrites
                or PostgresAtomicWriteMode.BatchedIndependentUpdates
                ? plan.Definition.Nodes.OfType<InvokeTransitionProcessNode>()
                    .Where(node => !creations.ContainsKey(node.Transition))
                    .Select(node => node.Continuation.Edge.Target).ToHashSet()
                : null;
            HashSet<ExecutionNodeId> assigned = [];
            foreach (var first in InContinuationOrder(plan))
            {
                if (assigned.Contains(first.Id) || !creations.ContainsKey(first.Transition)) continue;
                var projected = ValidateCreationKeys
                    && InputField(first.Input);
                if (!InputField(first.Subject) || !projected &&
                    (first.Input is not BindingExpr input || input.Binding != ProcessBindingIds.Input))
                    continue;
                var ordered = projected && orderedStarts?.Contains(first.Id) == true;
                var limit = ordered ? MaxOrderedCreations : MaxCreationChain;
                List<Step> steps = [];
                HashSet<SqlQualifiedTable> tables = [];
                var parameters = 0;
                for (var node = first; node is not null && steps.Count < limit;
                     node = plan.GetNode(node.Continuation.Edge.Target) as InvokeTransitionProcessNode)
                {
                    if (assigned.Contains(node.Id) || node.Receipt is not null || node.ReturnRejection
                        || node.Continuation.Output?.Binding == ProcessBindingIds.Input
                        || !creations.TryGetValue(node.Transition, out var creation)
                        || (projected
                            ? !InputField(node.Subject) || !InputField(node.Input)
                            : node.Subject != first.Subject || node.Input != first.Input
                                || creation.Plan.Definition.Input != plan.Definition.Input
                                || !tables.Add(creation.Writer.Mapping.Table))
                        || (parameters += creation.Writer.Mapping.Fields.Length) > ushort.MaxValue)
                        break;
                    steps.Add(new(node, creation));
                }
                if (steps.Count < 2) continue;
                // Keep ordinary groups addressable for paths that enter without a
                // staged update or cannot combine it. Pending results take priority
                // over those groups when the longer ordered dispatch actually ran.
                var prefix = steps.Take(MaxCreationChain).ToArray();
                batches.Add(first.Id, new(prefix, ValidateCreationKeys, projected ? plan : null, ordered)
                {
                    Extended = steps.Count > MaxCreationChain ? new([.. steps], true, plan, true) : null
                });
                foreach (var step in prefix) assigned.Add(step.Node.Id);
            }
            // PrepareLocalAsync already holds this update's row lock, even without an
            // earlier point read. Only defer it across an edge directly into the batch.
            foreach (var node in plan.Definition.Nodes.OfType<InvokeTransitionProcessNode>())
            {
                var target = node.Continuation.Edge.Target;
                if (batches.TryGetValue(target, out var next) && next.Projected)
                    beforeProjectedBatch.Add(node.Id, next.Extended ?? next);
                // A direct repeat uses the same repository and templates. Do not
                // predict the next key or cross a choice, receipt or read.
                if (PipelineUpdates
                    && !creations.ContainsKey(node.Transition) && node.Receipt is null
                    && plan.GetNode(target) is InvokeTransitionProcessNode { Receipt: null } successor
                    && successor.Transition == node.Transition)
                    pipelinedEdges.Add(node.Id, target);
            }
        }
    }

    // Each INSERT consumes its predecessor's RETURNING row. A lost identity fence
    // yields an empty source for every successor, even under concurrent creation.
    // Only preview immutable process input. The index must be a constant in a selected
    // branch, and the selector may only read the item or fields rooted in that item.
    readonly record struct InputProjection(FieldPath Path, int? Index, FieldPath Selector)
    {
        internal static bool TryBind(Expr expression, out InputProjection projection)
        {
            projection = default;
            int? index = null;
            FieldPath selector = default;
            if (expression is CallExpr { Function: ExprFunctionNames.ElementAt,
                Arguments: [FieldExpr source, ConstantExpr offset, var item] })
            {
                if (!offset.Value.TryGetInt32(out int position) || position < 0) return false;
                if (item is FieldExpr { Binding: null } field
                    && field.Path.Segments is [{ Kind: SegmentKind.Field, Segment: ExprFieldRoots.CurrentItem }, _, ..]
                    && FieldsOnly(field.Path))
                    selector = field.Path;
                else if (item is not CurrentItemExpr) return false;
                index = position;
                expression = source;
            }
            if (expression is not FieldExpr root || (root.Binding != ProcessBindingIds.Input && root.Binding != null)
                || !FieldsOnly(root.Path)) return false;
            projection = new(root.Path, index, selector);
            return true;
        }

        static bool FieldsOnly(FieldPath path)
        {
            foreach (var segment in path.Segments)
                if (segment.Kind != SegmentKind.Field) return false;
            return true;
        }

        internal bool TryRead(ObservationValue root, out ObservationValue value)
        {
            if (!root.TryGetField(Path, out value)) return false;
            if (Index is not { } index) return true;
            if (value.Kind != ObservationValueKind.Array || index >= value.Array.Length) return false;
            var item = value.Array[index];
            if (!Selector.Segments.IsDefault)
                return item.TryGetFieldSegments(Selector.Segments.AsSpan(1..), out value);
            value = item;
            return true;
        }
    }

    readonly record struct Arguments(string Id, PortableValue Input)
    {
        internal (TransitionDecision Decision, EntityObservationSnapshot? Candidate)? Prepared { get; init; }

        internal static bool TryProject(ObservationValue root, InvokeTransitionProcessNode node,
            CompiledTransitionPlan plan, CompiledProcessPlan process, out Arguments argument)
        {
            argument = default;
            if (!InputProjection.TryBind(node.Subject, out var subject) || !subject.TryRead(root, out var key)
                || key.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(key.String)
                || !InputProjection.TryBind(node.Input, out var data) || !data.TryRead(root, out var value)
                || value.Kind is ObservationValueKind.Null or ObservationValueKind.Undefined)
                return false;
            var input = PortableValue.Concrete(plan.Definition.Input, value);
            if (!PortableExecutionValidator.Validate(input, process.ValidationContext.ShapeGraph).IsValid)
                return false;
            argument = new(key.String, input);
            return true;
        }
    }

    readonly record struct Preview(CreationBatch Batch, ActivationId Activation, Arguments[] Items);

    sealed class CreationBatch(Step[] steps, bool validateKeys, CompiledProcessPlan? projection, bool ordered)
    {
        internal bool Projected => projection is not null;

        // A scheduling hint for this bound batch only. Concurrent outcomes may
        // overwrite each other. No key, candidate or permission crosses attempts.
        internal volatile bool DeferPreview;
        bool UseCommandTag => validateKeys && !Projected;
        internal Step[] Steps { get; } = steps;
        readonly InvokeTransitionProcessNode[] nodes = steps.Select(s => s.Node).ToArray();
        internal CreationBatch? Extended { get; init; }

        internal CreationBatch ForUpdate(LockedUpdate? update) =>
            Extended is { } longer && update is not null && longer.CanCombine(update.Repository) ? longer : this;

        readonly PostgresCommandPool? inserts = steps.Length > MaxCreationChain
            ? null : new(BuildSql(steps, validateKeys, validateKeys && projection is null));
        // Keys come only from this binding's finite registration, never from user values.
        readonly ConcurrentDictionary<PostgresEntityRepository, PostgresCommandPool> combined = new();
        readonly int parameterCount = steps.Sum(step => step.Creation.Writer.Mapping.Fields.Length);

        readonly ConcurrentDictionary<PostgresEntityRepository, OrderedWrites>? orderedWrites = ordered ? new() : null;

        bool CanCombine(PostgresEntityRepository repository)
        {
            if (validateKeys && repository.LocalMapping.Table.SchemaName is null) return false;
            if (parameterCount + repository.LocalReplace.Parameters.Length > ushort.MaxValue) return false;
            foreach (var step in Steps)
                if (step.Creation.Writer.Mapping.Table == repository.LocalMapping.Table) return false;
            return true;
        }

        // Immutable once published. Concurrent first uses can independently validate
        // in their own transactions. A failed or cancelled admission is never cached.
        volatile string[]? constraintNames;

        async Task ValidateKeysAsync(NpgsqlTransaction transaction, CancellationToken token)
        {
            var tables = Steps.DistinctBy(step => step.Creation.Writer.Mapping.Table).Select(step =>
            {
                var mapping = step.Creation.Writer.Mapping;
                var keys = new[] { mapping.PartitionField, mapping.IdentityField }.Distinct()
                    .Select(name => mapping.FieldByName[name].Column.Value);
                if (mapping.Table.SchemaName is null)
                    throw new InvalidOperationException("Primary-key batching requires schema-qualified tables.");
                return new PostgresCatalogSchema.Table(mapping.Table.ToSql(PostgresSqlDialect.Instance), [],
                    [new([.. keys], PostgresCatalogSchema.PrimaryKey)]);
            }).ToArray();
            var catalog = new PostgresCatalogSchema([.. tables]);
            var admission = await catalog.ValidateCreationKeysAsync(transaction, token).ConfigureAwait(false);
            constraintNames = [.. Steps.Select(step =>
                admission.FenceNames[step.Creation.Writer.Mapping.Table.ToSql(PostgresSqlDialect.Instance)].Single())];
        }

        int ConflictIndex(PostgresException error, string[] names)
        {
            // Only the last insert per table can raise a unique violation.
            for (var i = Steps.Length - 1; i >= 0; i--)
            {
                var table = Steps[i].Creation.Writer.Mapping.Table;
                if (error.SchemaName == table.SchemaName?.Value && error.TableName == table.TableName.Value
                    && error.ConstraintName == names[i])
                    return i;
            }
            return -1;
        }

        static string BuildSql(Step[] steps, bool admitted, bool useCommandTag, SqlCommandTemplate? update = null)
        {
            var dialect = PostgresSqlDialect.Instance;
            var writes = new List<string>();
            // An admitted table has a single possible conflict target. Leave its
            // last INSERT plain and identify any 23505 by schema, table and key.
            // Earlier occurrences must still stop the chain without ambiguity.
            var last = new Dictionary<SqlQualifiedTable, int>();
            if (admitted)
                for (var i = 0; i < steps.Length; i++)
                    last[steps[i].Creation.Writer.Mapping.Table] = i;
            var prefixes = new List<string>();
            var slot = 0;
            if (update is not null)
            {
                // Reuse the repository's exact key, partition, xmin and RETURNING clause.
                // A lost update fence must suppress *all* inserts.
                writes.Add($"w0 AS ({update.Text})");
                slot = update.Parameters.Length;
            }
            for (var i = 0; i < steps.Length; i++)
            {
                var mapping = steps[i].Creation.Writer.Mapping;
                var columns = mapping.Fields.Select(field => field.Column.ToSql(dialect))
                    .Append(mapping.VersionColumn.ToSql(dialect));
                var values = mapping.Fields.Select(_ => "$" + ++slot).Append("0::bigint");
                var keys = new[] { mapping.PartitionField, mapping.IdentityField }.Distinct()
                    .Select(name => mapping.FieldByName[name].Column.ToSql(dialect));
                var index = writes.Count;
                var source = index == 0 ? "" : $" FROM w{index - 1}";
                var plain = admitted && last[mapping.Table] == i;
                if (!plain && index > 0)
                    prefixes.Add($"(SELECT {index} FROM w{index - 1})");
                var conflict = plain ? "" : $" WHERE TRUE ON CONFLICT ({string.Join(", ", keys)}) DO NOTHING";
                var insert = $"INSERT INTO {mapping.Table.ToSql(dialect)} ({string.Join(", ", columns)}) " +
                    $"SELECT {string.Join(", ", values)}{source}{conflict}";
                // Admitted primary-key inserts either write one row or throw. A final
                // INSERT tag confirms the whole chain without a scalar result set.
                if (useCommandTag && i == steps.Length - 1)
                    return $"WITH {string.Join(", ", writes)} {insert}";
                writes.Add($"w{index} AS ({insert} RETURNING 1)");
            }
            // Each source is empty or a singleton. Probe the terminal row first,
            // then just the predecessors of fences that could silently stop it.
            // Zero covers a stale update or a conflict at the very first insert.
            prefixes.Add($"(SELECT {writes.Count} FROM w{writes.Count - 1})");
            prefixes.Reverse();
            return $"WITH {string.Join(", ", writes)} SELECT COALESCE({string.Join(", ", prefixes)}, 0)::bigint";
        }

        // Resolve the entire independent chain before authorizing any candidate.
        // A missing or invalid projection leaves evaluation to the ordinary reducer.
        Arguments[]? Project(PortableValue? processInput)
        {
            if (processInput?.Value is not { } root || projection is null) return null;
            var arguments = new Arguments[Steps.Length];
            for (var i = 0; i < Steps.Length; i++)
            {
                var (node, creation) = Steps[i];
                if (!Arguments.TryProject(root, node, creation.Plan, projection, out arguments[i]))
                    return null;
            }
            return arguments;
        }

        // Only direct projected successors qualify. The ordinary path remains
        // authoritative for errors: a missing row, failed fence or denied update
        // must win over any fault in a creation the reducer may never reach.
        internal Preview? TryPreview(PortableValue? input, string partition, ActivationId activation, CancellationToken token)
        {
            try
            {
                if (Project(input) is not { } items) return null;
                for (var i = 0; i < items.Length; i++)
                {
                    if (token.IsCancellationRequested) return null;
                    var creation = Steps[i].Creation;
                    var argument = items[i];
                    var evaluated = creation.Writer.Evaluate(partition, argument.Id, creation.Plan, argument.Input, activation);
                    if (evaluated.Candidate is null) return null;
                    items[i] = argument with { Prepared = evaluated };
                }
                return new(this, activation, items);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return null;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<BatchResults?> ExecuteAsync(Session session, OperationContext context,
            string partition, string id, ProcessTransitionInvocation invocation,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize)
        {
            var preview = session.Upcoming;
            session.Upcoming = null;
            var arguments = preview is { } ready && ready.Batch == this && ready.Activation == invocation.Activation
                ? ready.Items : Project(session.Input);
            if (Projected && (arguments is null || arguments[0].Id != id || arguments[0].Input != invocation.Input))
                return null;
            if (session.Update is { } prior && !CanCombine(prior.Repository))
                await session.FlushUpdate(context).ConfigureAwait(false);
            var update = session.Update;
            var writes = update is null ? null : orderedWrites?.GetOrAdd(update.Repository,
                static (repo, steps) => new OrderedWrites(repo, steps), Steps);
            var commands = writes is not null ? null
                : update is null ? inserts
                : combined.GetOrAdd(update.Repository,
                static (repo, args) => new PostgresCommandPool(BuildSql(args.Steps, args.validateKeys,
                    args.UseCommandTag, repo.LocalReplace)), (Steps, validateKeys, UseCommandTag));
            var command = commands?.Take();
            var batch = writes?.Take();
            var results = new ProcessOperationResult[Steps.Length];
            IDisposable lease = (IDisposable?)batch ?? command
                ?? throw new InvalidOperationException("Missing atomic write command.");
            try
            {
                var offset = 0;
                if (update is not null)
                {
                    update.Repository.BindLocalReplace(command?.Parameters ?? batch!.BatchCommands[0].Parameters, update.Write);
                    offset = update.Repository.LocalReplace.Parameters.Length;
                }
                for (var i = 0; i < Steps.Length; i++)
                {
                    var (node, creation) = Steps[i];
                    try
                    {
                        var argument = arguments?[i] ?? new Arguments(id, invocation.Input);
                        var (decision, candidate) = await creation.Writer.PrepareAsync(context, partition, argument.Id,
                            creation.Plan, argument.Input, invocation.Activation, authorize, argument.Prepared).ConfigureAwait(false);
                        if (candidate is null)
                        {
                            lease.Dispose();
                            return null;
                        }
                        if (batch is null)
                            creation.Writer.Bind(command!.Parameters, offset, candidate);
                        else
                            creation.Writer.Bind(batch.BatchCommands[i + 1].Parameters, 0, candidate);
                        offset += creation.Writer.Mapping.Fields.Length;
                        results[i] = ProjectAtomicTransition(decision, true, false, node.Id.Value);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        if (i == 0)
                        {
                            await session.FlushUpdate(context).ConfigureAwait(false);
                            throw;
                        }
                        // Execute the prefix ordinarily so an earlier conflict still wins.
                        // Never retry a failed authorization or report it against the first node.
                        lease.Dispose();
                        session.DeferredFault = (node.Id, ExceptionDispatchInfo.Capture(error));
                        return null;
                    }
                }
                var transaction = session.RequireCommit();
                if (validateKeys && constraintNames is null)
                    await ValidateKeysAsync(transaction, context.CancellationToken).ConfigureAwait(false);
                if (batch is not null)
                {
                    if (writes is null || constraintNames is null)
                        throw new InvalidOperationException("Ordered writes require admitted creation keys.");
                    var completed = await writes.ExecuteAsync(batch, transaction, constraintNames, context.CancellationToken)
                        .ConfigureAwait(false);
                    session.Update = null;
                    return new(nodes, invocation, id, arguments, results, completed);
                }
                command!.Connection = transaction.Connection;
                command.Transaction = transaction;
                var length = Steps.Length + (update is null ? 0 : 1);
                long count;
                if (UseCommandTag)
                {
                    // Trigger/rule-free inserts cannot silently suppress a row. Only
                    // the pending revision fence can leave the final source empty.
                    count = await command.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false) switch
                    {
                        1 => length,
                        0 when update is not null => 0,
                        _ => throw new InvalidOperationException("Invalid final atomic insert count.")
                    };
                }
                else if (await command.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false) is long prefix
                    && prefix >= 0 && prefix <= length)
                    count = prefix;
                else
                    throw new InvalidOperationException("Invalid atomic write prefix.");
                if (update is not null)
                {
                    if (count == 0)
                        throw new ObservationConcurrencyConflictException(
                            $"Observation '{update.Repository.EntityType}:{update.Write.Entity.EntityId.Value}' failed optimistic concurrency validation.");
                    session.Update = null;
                    count--;
                }
                commands!.Return(command);
                return new(nodes, invocation, id, arguments, results, (int)count);
            }
            catch (PostgresException error) when (validateKeys && error.SqlState == PostgresErrorCodes.UniqueViolation && error.Where is null
                && command?.Transaction is not null && constraintNames is { } names
                && ConflictIndex(error, names) is var index && index >= 0)
            {
                // Only this table's INSERT could reach its admitted key. Every preceding
                // RETURNING produced a row. Deliver that provisional prefix to the reducer.
                // PostgreSQL aborted the transaction and Pending blocks any commit.
                lease.Dispose();
                session.Update = null;
                return new(nodes, invocation, id, arguments, results, index);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    // The reducer still visits and validates every operation. Do not publish a
    // success for the conflicting node or let an undelivered prefix commit.
    sealed class BatchResults(InvokeTransitionProcessNode[] nodes, ProcessTransitionInvocation first, string id,
        Arguments[]? arguments, ProcessOperationResult[] results, int completed, LockedUpdate? last = null,
        ExceptionDispatchInfo? fault = null)
    {
        int index;

        internal ProcessOperationResult Take(Session session, ProcessTransitionInvocation invocation, string subject)
        {
            var node = nodes[index];
            var expected = arguments?[index] ?? new Arguments(id, first.Input);
            if (node.Id != invocation.Node || node.Transition != invocation.Definition || subject != expected.Id
                || invocation.Token != first.Token || invocation.Occurrence != first.Occurrence + index
                || invocation.Activation != first.Activation || invocation.Continuation != first.Continuation
                || invocation.Input != expected.Input || invocation.ReturnRejection)
                throw new InvalidOperationException("Unexpected transition in atomic batch.");
            if (index == completed)
            {
                fault?.Throw();
                return CreationConflict(node.Id);
            }
            var result = results[index++];
            if (index == results.Length)
            {
                session.Pending = null;
                session.Update = last;
            }
            return result;
        }
    }
}
