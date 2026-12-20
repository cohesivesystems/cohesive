using System.Text.Json.Serialization;
using Cohesive.Execution;

namespace Cohesive.Integrations;

/// <summary>One bounded acquire, atomic application, and source settlement composition.</summary>
/// <param name="Acquire">Exact Request acquiring complete, replayable work; its payload owns range or cursor semantics.</param>
/// <param name="Publish">Exact Request atomically accepting destination effects, application coverage, and operation evidence.</param>
/// <param name="AdvanceLedger">Optional exact Request advancing a separate ledger from confirmed publication evidence before settlement.</param>
/// <param name="PublicationTarget">Optional typed command bound to the publication request.</param>
/// <param name="Settle">Exact Request settling source work after publication and any separate ledger advancement; its payload receives prior-step evidence.</param>
/// <remarks>
/// The surrounding execution document identifies and versions the application binding. Each Request has one
/// successful result; its result schema and revision must equal the following Request's payload contract. Payloads must carry
/// the work, source/destination scope, and settlement references needed by the next step. Their exact contracts are
/// the authority, not a second generic ingestion envelope. Publication includes normalization/validation or invokes
/// an application Process that performs them. An optional AdvanceLedger Request selects the separate-ledger profile.
/// Early acknowledgment is unsupported. Request declarations are requirements, not proof that a physical adapter preserves them.
/// </remarks>
public sealed record IngestionDefinition(
    RequestContractReference Acquire,
    RequestContractReference Publish,
    RequestContractReference Settle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RequestContractReference? AdvanceLedger = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProcessPublicationTarget? PublicationTarget = null)
{
    /// <summary>Finite cursor termination rule. Absent for live and non-cursor protocols.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CursorEnd? End { get; init; }
}

/// <summary>What proves the source has ended. An empty page with a new token always advances.</summary>
public enum CursorEnd
{
    /// <summary>An empty page repeating the requested cursor, including the initial null cursor.</summary>
    EmptyPage,
    /// <summary>No next token. Records on the final page must still be published.</summary>
    NullCursor
}
