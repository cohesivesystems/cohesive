using System.Linq.Expressions;

namespace Cohesive.Integrations;

/// <summary>Identity supplied by the host and the source record. A correction must reuse both ID and revision.</summary>
public sealed record IngestionIssueKey
{
    /// <summary>Validate the full consumer scope and bounded record identity.</summary>
    public IngestionIssueKey(IngestionLedgerAddress address, string recordId, long revision)
    {
        ArgumentNullException.ThrowIfNull(address);
        address.Validate();
        IngestionLedgerAddress.Require(recordId);
        Address = address;
        RecordId = recordId;
        Revision = revision;
    }

    /// <summary>Trusted flow, source, destination and partition.</summary>
    public IngestionLedgerAddress Address { get; }

    /// <summary>Stable record identity within the source.</summary>
    public string RecordId { get; }

    /// <summary>Source revision, independent of ledger progress.</summary>
    public long Revision { get; }
}

/// <summary>Retain the first reason code even after resolution. Never store the raw record.</summary>
public sealed record IngestionIssue(string Reason, bool Resolved);

/// <summary>Durable issue receipts. An ambiguous write must throw and prevent page advancement.</summary>
public interface IIngestionIssueStore
{
    /// <summary>Insert once. Preserve the original reason and never reopen a resolved key.</summary>
    ValueTask RecordAsync(IngestionIssueKey key, string reason, CancellationToken ct);

    /// <summary>Resolve an existing issue only. Repeats and never-invalid keys are no-ops.</summary>
    ValueTask ResolveAsync(IngestionIssueKey key, CancellationToken ct);

    /// <summary>Read the exact scoped receipt, or null when no issue exists.</summary>
    ValueTask<IngestionIssue?> FindAsync(IngestionIssueKey key, CancellationToken ct);
}

/// <summary>Ordered source normalization. A non-null reason records an issue. Accepted
/// publication resolves an issue at exactly this key and revision. Names refer to the normalized record.</summary>
public sealed record IngestionIsolationPolicy(string Key, string Revision, string Reason)
{
    internal bool IsValid() =>
        Valid(Key) && Valid(Revision) && Valid(Reason) && Key != Revision && Revision != Reason && Key != Reason;

    static bool Valid(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 256 &&
        !name.Any(c => char.IsControl(c) || c == '.' || char.IsWhiteSpace(c));

    /// <summary>Lower three direct property selectors to data. No classifier callback is retained.</summary>
    public static IngestionIsolationPolicy For<T>(Expression<Func<T, string>> key, Expression<Func<T, long>> revision,
        Expression<Func<T, string?>> reason)
    {
        var policy = new IngestionIsolationPolicy(Field(key), Field(revision), Field(reason));
        if (!policy.IsValid()) throw new ArgumentException("Expected three distinct direct record properties.");
        return policy;
    }

    static string Field(LambdaExpression selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var body = selector.Body;
        if (body is UnaryExpression { NodeType: ExpressionType.Convert, Method: null, Type: var target,
            Operand: var operand } && target == typeof(long) && operand.Type == typeof(int))
            body = operand;
        if (body is MemberExpression { Member: System.Reflection.PropertyInfo { GetMethod.IsPublic: true } property,
            Expression: var receiver } && receiver == selector.Parameters[0])
            return property.Name;
        throw new ArgumentException("Select one direct public record property, without computation.", nameof(selector));
    }
}

/// <summary>Realize a portable isolation policy against the normalized record and durable issue store.</summary>
public sealed class IngestionRecordIsolation<TRecord>
{
    readonly IIngestionIssueStore store;
    readonly Func<TRecord, string> id;
    readonly Func<TRecord, long> revision;
    readonly Func<TRecord, string?> reasonCode;

    /// <summary>Exact binding compiled into the ingestion contract and retained on the checkpoint.</summary>
    public IngestionIsolationPolicy Policy { get; }

    /// <summary>Check the declared normalized record shape before starting acquisition.</summary>
    public IngestionRecordIsolation(IIngestionIssueStore store, IngestionIsolationPolicy policy)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.IsValid()) throw new ArgumentException("Invalid isolation policy.", nameof(policy));
        Policy = policy;
        id = Getter<string>(policy.Key);
        revision = Getter<long>(policy.Revision);
        reasonCode = Getter<string?>(policy.Reason);
    }

    static Func<TRecord, TValue> Getter<TValue>(string name)
    {
        var record = Expression.Parameter(typeof(TRecord));
        var property = typeof(TRecord).GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        if (property?.GetMethod?.IsPublic != true || property.GetIndexParameters().Length != 0)
            throw new ArgumentException($"Expected public record property '{name}'.");
        Expression value = Expression.Property(record, property);
        if (value.Type == typeof(int) && typeof(TValue) == typeof(long)) value = Expression.Convert(value, typeof(long));
        if (value.Type != typeof(TValue)) throw new ArgumentException($"Wrong record property type for '{name}'.");
        return Expression.Lambda<Func<TRecord, TValue>>(value, record).Compile(preferInterpretation: true);
    }

    internal async ValueTask<PublicationDecision?> ProcessAsync(IngestionLedgerAddress address, TRecord item,
        Func<TRecord, CancellationToken, ValueTask<PublicationDecision>> publish, CancellationToken ct)
    {
        var key = new IngestionIssueKey(address, id(item), revision(item));
        if (reasonCode(item) is { } reason)
        {
            IngestionLedgerAddress.Require(reason);
            await store.RecordAsync(key, reason, ct).ConfigureAwait(false);
            return null; // Accounted for, without manufacturing a successful command outcome.
        }

        var decision = await publish(item, ct).ConfigureAwait(false);
        if (decision == PublicationDecision.Accepted)
            await store.ResolveAsync(key, ct).ConfigureAwait(false);
        return decision;
    }
}
