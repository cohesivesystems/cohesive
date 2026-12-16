using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Authoring;

/// <summary>Authoring-order IDs for transition steps without explicit names.</summary>
/// <remarks>These overloads delegate to the named builders, including their validation and
/// source attribution. Instance methods take precedence for existing calls such as null constants.</remarks>
public static class TransitionNodeDefaults
{
    extension<TEntity, TInput, TOutcome>(TransitionSequenceBuilder<TEntity, TInput, TOutcome> steps) where TEntity : notnull
    {
        /// <summary>Authors Let with an automatic node ID.</summary>
        public TransitionLocal<TValue> Let<TValue>(
            Expression<Func<TEntity, TInput, TValue>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "")
        {
            var id = steps.Context.NextConventionId("let");
            return steps.Let(id, new ValueBindingId(id.Value), value, sourceFile, sourceLine, sourceMember);
        }

        /// <summary>Authors Set with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Set<TValue>(
            Expression<Func<TEntity, TValue>> field,
            TransitionLocal<TValue> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Set(steps.Context.NextConventionId("set"), field, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Remove with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Remove<TValue>(
            Expression<Func<TEntity, TValue>> field,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Remove(steps.Context.NextConventionId("remove"), field, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Increment with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Increment<TValue>(
            Expression<Func<TEntity, TValue>> field,
            Expression<Func<TEntity, TInput, TValue>> amount,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Increment(steps.Context.NextConventionId("increment"), field, amount, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors AddToSet with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> AddToSet<TValue>(
            Expression<Func<TEntity, IReadOnlyList<TValue>>> field,
            Expression<Func<TEntity, TInput, TValue>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.AddToSet(steps.Context.NextConventionId("add-to-set"), field, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Append with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Append<TValue>(
            Expression<Func<TEntity, IReadOnlyList<TValue>>> field,
            Expression<Func<TEntity, TInput, TValue>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Append(steps.Context.NextConventionId("append"), field, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors UpsertOwnedChild with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> UpsertOwnedChild<TChild, TIdentity>(
            Expression<Func<TEntity, IReadOnlyList<TChild>>> field,
            Expression<Func<TChild, TIdentity>> identityField,
            Expression<Func<TEntity, TInput, TIdentity>> identity,
            Expression<Func<TEntity, TInput, TChild>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.UpsertOwnedChild(steps.Context.NextConventionId("upsert-owned-child"), field, identityField, identity, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors RemoveOwnedChild with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> RemoveOwnedChild<TChild, TIdentity>(
            Expression<Func<TEntity, IReadOnlyList<TChild>>> field,
            Expression<Func<TChild, TIdentity>> identityField,
            Expression<Func<TEntity, TInput, TIdentity>> identity,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.RemoveOwnedChild(steps.Context.NextConventionId("remove-owned-child"), field, identityField, identity, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Set with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Set<TValue>(
            Expression<Func<TEntity, Field<TValue>>> field,
            TransitionLocal<TValue> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Set(steps.Context.NextConventionId("set"), field, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Remove with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Remove<TValue>(
            Expression<Func<TEntity, Field<TValue>>> field,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Remove(steps.Context.NextConventionId("remove"), field, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Increment with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Increment<TValue>(
            Expression<Func<TEntity, Field<TValue>>> field,
            Expression<Func<TEntity, TInput, TValue>> amount,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Increment(steps.Context.NextConventionId("increment"), field, amount, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors AddToSet with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> AddToSet<TValue>(
            Expression<Func<TEntity, Field<IReadOnlyList<TValue>>>> field,
            Expression<Func<TEntity, TInput, TValue>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.AddToSet(steps.Context.NextConventionId("add-to-set"), field, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Append with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Append<TValue>(
            Expression<Func<TEntity, Field<IReadOnlyList<TValue>>>> field,
            Expression<Func<TEntity, TInput, TValue>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Append(steps.Context.NextConventionId("append"), field, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors UpsertOwnedChild with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> UpsertOwnedChild<TChild, TIdentity>(
            Expression<Func<TEntity, Field<IReadOnlyList<TChild>>>> field,
            Expression<Func<TChild, TIdentity>> identityField,
            Expression<Func<TEntity, TInput, TIdentity>> identity,
            Expression<Func<TEntity, TInput, TChild>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.UpsertOwnedChild(steps.Context.NextConventionId("upsert-owned-child"), field, identityField, identity, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors RemoveOwnedChild with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> RemoveOwnedChild<TChild, TIdentity>(
            Expression<Func<TEntity, Field<IReadOnlyList<TChild>>>> field,
            Expression<Func<TChild, TIdentity>> identityField,
            Expression<Func<TEntity, TInput, TIdentity>> identity,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.RemoveOwnedChild(steps.Context.NextConventionId("remove-owned-child"), field, identityField, identity, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Choose with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Choose(
            Action<TransitionChoiceBuilder<TEntity, TInput, TOutcome>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Choose(steps.Context.NextConventionId("choose"), configure, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Match with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Match<TValue>(
            Expression<Func<TEntity, TInput, TValue>> value,
            Action<TransitionMatchBuilder<TEntity, TInput, TOutcome, TValue>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Match(steps.Context.NextConventionId("match"), value, configure, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Match with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Match<TValue>(
            TransitionLocal<TValue> value,
            Action<TransitionMatchBuilder<TEntity, TInput, TOutcome, TValue>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Match(steps.Context.NextConventionId("match"), value, configure, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Emit with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Emit<TPayload>(
            ExecutionDefinitionReference contract,
            Expression<Func<TEntity, TInput, TPayload>> payload,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Emit(steps.Context.NextConventionId("emit"), contract, payload, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors MoveMachine with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> MoveMachine(
            ExecutionDefinitionReference machine,
            ExecutionNodeId edge,
            Expression<Func<TEntity, TInput, TOutcome>> rejection,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.MoveMachine(steps.Context.NextConventionId("move-machine"), machine, edge, rejection, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Return with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Return(
            TransitionOutcomeDisposition disposition,
            Expression<Func<TEntity, TInput, TOutcome>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Return(steps.Context.NextConventionId("return"), disposition, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Return with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Return(
            Expression<Func<TEntity, TInput, TOutcome>> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Return(steps.Context.NextConventionId("return"), TransitionOutcomeDisposition.Applied, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Return with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Return(
            TransitionOutcomeDisposition disposition,
            TOutcome value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Return(steps.Context.NextConventionId("return"), disposition, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Return with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Return(
            TransitionOutcomeDisposition disposition,
            TransitionLocal<TOutcome> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Return(steps.Context.NextConventionId("return"), disposition, value, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Return with an automatic node ID.</summary>
        public TransitionSequenceBuilder<TEntity, TInput, TOutcome> Return(
            TransitionLocal<TOutcome> value,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Return(steps.Context.NextConventionId("return"), TransitionOutcomeDisposition.Applied, value, sourceFile, sourceLine, sourceMember);
    }

    extension<TEntity, TInput, TOutcome>(TransitionBuilder<TEntity, TInput, TOutcome> steps) where TEntity : notnull
    {
        /// <summary>Authors CreatesFrom with an automatic node ID.</summary>
        public TransitionBuilder<TEntity, TInput, TOutcome> CreatesFrom<TState>(
            Expression<Func<TInput, TState>> initialObservation,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.CreatesFrom(steps.Context.NextConventionId("creates-from"), initialObservation, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Invariant with an automatic node ID.</summary>
        public TransitionBuilder<TEntity, TInput, TOutcome> Invariant(
            Expression<Func<TEntity, bool>> predicate,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Invariant(steps.Context.NextConventionId("invariant"), predicate, sourceFile, sourceLine, sourceMember);
    }

    extension<TEntity, TInput, TOutcome>(TransitionChoiceBuilder<TEntity, TInput, TOutcome> steps) where TEntity : notnull
    {
        /// <summary>Authors Case with an automatic node ID.</summary>
        public TransitionChoiceBuilder<TEntity, TInput, TOutcome> Case(
            Expression<Func<TEntity, TInput, bool>> predicate,
            Action<TransitionSequenceBuilder<TEntity, TInput, TOutcome>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Case(steps.Context.NextConventionId("case"), predicate, configure, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Fallback with an automatic node ID.</summary>
        public TransitionChoiceBuilder<TEntity, TInput, TOutcome> Fallback(
            Action<TransitionSequenceBuilder<TEntity, TInput, TOutcome>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Fallback(steps.Context.NextConventionId("fallback"), configure, sourceFile, sourceLine, sourceMember);
    }

    extension<TEntity, TInput, TOutcome, TValue>(TransitionMatchBuilder<TEntity, TInput, TOutcome, TValue> steps) where TEntity : notnull
    {
        /// <summary>Authors Case with an automatic node ID.</summary>
        public TransitionMatchBuilder<TEntity, TInput, TOutcome, TValue> Case(
            TValue pattern,
            Action<TransitionSequenceBuilder<TEntity, TInput, TOutcome>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Case(steps.Context.NextConventionId("case"), pattern, configure, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Absent with an automatic node ID.</summary>
        public TransitionMatchBuilder<TEntity, TInput, TOutcome, TValue> Absent(
            Action<TransitionSequenceBuilder<TEntity, TInput, TOutcome>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Absent(steps.Context.NextConventionId("absent"), configure, sourceFile, sourceLine, sourceMember);

        /// <summary>Authors Fallback with an automatic node ID.</summary>
        public TransitionMatchBuilder<TEntity, TInput, TOutcome, TValue> Fallback(
            Action<TransitionSequenceBuilder<TEntity, TInput, TOutcome>> configure,
            [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
            [CallerMemberName] string sourceMember = "") =>
            steps.Fallback(steps.Context.NextConventionId("fallback"), configure, sourceFile, sourceLine, sourceMember);
    }
}
