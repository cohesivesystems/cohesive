using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Integrations.Authoring;

/// <summary>An entity request whose retained decision may have no receipt, for example a decline.</summary>
public sealed class EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> where TEntity : class
{
    readonly Func<TEntity,TDisposition> retained;

    internal EntityDecisionEffect(DomainEntity<TEntity> entity, RequestContractReference request,
        FieldPath key, ImmutableArray<EffectInputField> input, ImmutableArray<EffectCondition> conditions,
        Transition<TEntity,TDisposition,TOutcome> record, Func<TEntity,TDisposition> retained)
    {
        Entity = entity;
        Request = request;
        Key = key;
        Input = input;
        Conditions = conditions;
        Record = record;
        this.retained = retained;
    }

    /// <summary>Owning entity.</summary>
    public DomainEntity<TEntity> Entity { get; }
    /// <summary>Declared provider contract, including its failure alternative.</summary>
    public RequestContractReference Request { get; }
    /// <summary>Durable request identity.</summary>
    public FieldPath Key { get; }
    /// <summary>Provider payload fields.</summary>
    public ImmutableArray<EffectInputField> Input { get; }
    /// <summary>Necessary state conditions derived from the completion transition.</summary>
    public ImmutableArray<EffectCondition> Conditions { get; }
    /// <summary>Transition recording the selected decision.</summary>
    public Transition<TEntity,TDisposition,TOutcome> Record { get; }

    /// <summary>Test the pending state without executing or contacting a provider.</summary>
    public bool IsPending(ObservationValue row) => Conditions.All(test => test.Matches(row));

    /// <summary>Read the key and provider payload from a pending row.</summary>
    public (string Key, TInput Input) Prepare(ObservationValue row)
    {
        if (!IsPending(row)) throw new InvalidOperationException("The request is not eligible.");
        var key = EntityRequestDefinition.Text(row, Key);
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Missing durable request key.");
        return (key, EntityRequestDefinition.Project(row, Input).Deserialize<TInput>()!);
    }

    /// <summary>Require the same identity and exact decision, with delivery no longer pending.</summary>
    public bool Retains(TEntity state, string key, TDisposition disposition)
    {
        var row = ObservationValue.FromObject(state);
        return EntityRequestDefinition.Text(row, Key) == key && !IsPending(row)
            && EqualityComparer<TDisposition>.Default.Equals(retained(state), disposition);
    }
}
