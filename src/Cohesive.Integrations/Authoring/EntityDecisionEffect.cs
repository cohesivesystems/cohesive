using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Integrations.Authoring;

/// <summary>An entity request whose retained decision may have no receipt, for example a decline.</summary>
public sealed class EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> where TEntity : class
{
    readonly Func<TEntity,string,TInput,TDisposition> readback;

    internal EntityDecisionEffect(DomainEntity<TEntity> entity, RequestContractReference request,
        FieldPath key, ImmutableArray<EffectInputField> input, ImmutableArray<EffectCondition> conditions,
        Transition<TEntity,TDisposition,TOutcome> record, Func<TEntity,string,TInput,TDisposition> readback, bool consumesKey)
    {
        Entity = entity;
        Request = request;
        Key = key;
        Input = input;
        Conditions = conditions;
        Record = record;
        this.readback = readback;
        ConsumesKey = consumesKey;
    }

    /// <summary>Completion must clear the outstanding key and preserve the decision in entity state.</summary>
    public bool ConsumesKey { get; }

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
        return (key, EntityRequestDefinition.Project(row, Input).Deserialize<TInput>(bytesEncoding: ObservationBytesJsonEncoding.Base64String)!);
    }

    /// <summary>Verify a decision with a retained key. For consumed keys the original input is required.</summary>
    public bool Retains(TEntity state, string key, TDisposition disposition)
    {
        if (ConsumesKey)
            throw new InvalidOperationException("Pass the original input to verify a consumed decision.");
        return Retains(state, key, default!, disposition);
    }

    /// <summary>Verify the terminal key policy and decision against the original, fenced request.</summary>
    public bool Retains(TEntity state, string key, TInput input, TDisposition disposition) =>
        RetentionFailure(state, key, input, disposition) is null;

    /// <summary>Check the terminal key policy and recorded decision without exposing their values.</summary>
    public EffectRetentionFailure? RetentionFailure(TEntity state, string key, TInput input, TDisposition disposition)
    {
        if (string.IsNullOrWhiteSpace(key)) return EffectRetentionFailure.KeyMismatch;
        var row = ObservationValue.FromObject(state);
        if (EntityRequestDefinition.Text(row, Key) != (ConsumesKey ? "" : key))
            return EffectRetentionFailure.KeyMismatch;
        if (IsPending(row)) return EffectRetentionFailure.DecisionMismatch;
        if (ConsumesKey) ArgumentNullException.ThrowIfNull(input);
        var actual = readback(state, key, input);
        return EqualityComparer<TDisposition>.Default.Equals(actual, disposition) ? null : EffectRetentionFailure.DecisionMismatch;
    }
}
