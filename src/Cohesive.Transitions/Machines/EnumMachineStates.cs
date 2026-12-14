using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Machines;
using Cohesive.Prelude;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Transitions.Machines;

/// <summary>Enum members identify machine states by CLR name. The discriminator retains its normal serialized value.</summary>
public sealed class EnumMachineStates<TEnum> where TEnum : struct, Enum
{
    readonly MachineAuthor machine;
    readonly Dictionary<TEnum, MachineState> states;

    internal EnumMachineStates(MachineAuthor machine, TEnum initial, TEnum[] finals, string file, int line)
    {
        this.machine = machine;
        var members = Enum.GetValues<TEnum>();
        if (members.Distinct().Count() != members.Length)
            throw new ArgumentException($"Enum '{typeof(TEnum).Name}' has aliases. Each state requires a distinct value.");
        if (!Enum.IsDefined(initial) || finals.Any(value => !Enum.IsDefined(value)))
            throw new ArgumentException("Initial and final states must be declared enum members.");
        states = members.ToDictionary(value => value, value => machine.State(Enum.GetName(value)!, file, line));
        this[initial].Initial();
        foreach (var final in finals) this[final].Final();
    }

    /// <summary>Resolves the owner-scoped state for a declared enum member.</summary>
    public MachineState this[TEnum value] => states.TryGetValue(value, out var state) ? state :
        throw new ArgumentOutOfRangeException(nameof(value), value, "No enum state was declared for this value.");

    /// <summary>Freezes the machine and maps each state to its enum value.</summary>
    public MachineDiscriminatorBinding<TEntity, TEnum> Bind<TEntity>(Expression<Func<TEntity, TEnum>> field)
        where TEntity : notnull
    {
        var definition = machine.Build();
        if (definition.States.Length != states.Count)
            throw new ArgumentException("The machine contains a state without an enum member.");
        var binding = new MachineDiscriminatorBinding<TEntity, TEnum>(definition, field);
        foreach (var (value, state) in states) binding.Map(state, value);
        return binding;
    }
}

/// <summary>Typed shorthand for flat enum-backed lifecycles and no-input actions.</summary>
public static class EnumLifecycleAuthoring
{
    /// <summary>Declares a state for every named enum member and selects the initial and final states.</summary>
    public static EnumMachineStates<TEnum> EnumStates<TEnum>(this MachineAuthor machine, TEnum initial,
        TEnum[]? finals = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        where TEnum : struct, Enum => new(machine ?? throw new ArgumentNullException(nameof(machine)), initial, finals ?? [], file, line);

    /// <summary>Declares a no-input transition that moves by action and returns a constant outcome.</summary>
    public static Transition<TEntity, Unit, TOutcome> OnAction<TEntity, TOutcome>(this DomainEntity<TEntity> entity,
        MachineAction action, Expression<Func<TEntity, Unit, TOutcome>> rejected, TOutcome applied,
        ExecutionRevisionId revision, ExecutionDefinitionId? id = null,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0, [CallerMemberName] string member = "")
        where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        return entity.Transition<TOutcome>(id ?? new(entity.Definition.Name.Value + "/" + action.Id), revision,
            body => body.Move(action, rejected).Return(applied, file, line, member), file, line, member);
    }
}
