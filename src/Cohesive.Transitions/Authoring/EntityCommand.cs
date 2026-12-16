using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Transitions.Authoring;

/// <summary>Canonical transition and exact event documents collected during authoring.</summary>
public sealed class EntityCommand<TEntity, TInput, TOutcome> where TEntity : notnull
{
    internal EntityCommand(Transition<TEntity, TInput, TOutcome> transition, IEnumerable<ExecutionDefinitionDocument> events)
    {
        Transition = transition;
        Events = events.ToImmutableArray();
        var validation = InteractionContractCatalog.TryCreate(Events, out var catalog);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join(Environment.NewLine, validation.Diagnostics.Select(d => d.Message)));
        Contracts = catalog!;
    }

    /// <summary>Canonical operation, including node provenance and diagnostics.</summary>
    public Transition<TEntity, TInput, TOutcome> Transition { get; }
    /// <summary>Use these documents alongside the transition for inspection and export.</summary>
    public ImmutableArray<ExecutionDefinitionDocument> Events { get; }
    /// <summary>Exact contracts required to lower typed event emissions.</summary>
    public InteractionContractCatalog Contracts { get; }
}

/// <summary>Opt-in C# naming conventions for direct entity commands.</summary>
public static class EntityCommandAuthoring
{
    internal static string Name(Type type)
    {
        if (type.IsGenericType || type.IsArray || type.IsPrimitive || type == typeof(string))
            throw new ArgumentException("Specify a stable ID for a generic, scalar or array command/event.");
        return JsonNamingPolicy.KebabCaseLower.ConvertName(type.Name);
    }

    /// <summary>Derive an event ID from the entity and payload type under the command's revision.</summary>
    /// <remarks>Use the typed contract overload to independently pin event identity or revision.</remarks>
    public static TransitionSequenceBuilder<TEntity, TInput, TOutcome> Emit<TEntity, TInput, TOutcome, TPayload>(
        this TransitionSequenceBuilder<TEntity, TInput, TOutcome> steps,
        Expression<Func<TEntity, TInput, TPayload>> payload,
        [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0,
        [CallerMemberName] string sourceMember = "") where TEntity : notnull
    {
        var contract = steps.Context.ConventionalEvent<TPayload>();
        return steps.Emit(contract, payload, sourceFile, sourceLine, sourceMember);
    }
}
