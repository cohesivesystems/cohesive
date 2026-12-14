using System.Collections.Immutable;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Cohesive.Processes.IR;
using Cohesive.Transitions.IR;
using Cohesive.Model.Serialization;
using Cohesive.Semantics;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Cohesive.Adapters.Mcp.Development;

// The server advertises authoring guidance independently of project package installation.
// Keep this bounded index ahead of possibly long subject lists in the MCP response.
internal sealed record AuthoringCapability(string Kind, int ExportedCount, string Guidance, string? LearnTopic);

internal sealed record WorkspaceDiscovery(
    ImmutableArray<AuthoringCapability> AuthoringCapabilities,
    ImmutableArray<WorkspaceSubject> Items, int Total, int? NextOffset)
{
    public static WorkspaceDiscovery From(WorkspaceInventory inventory)
    {
        AuthoringCapability Entry(string kind, string guidance, string? topic = null)
            => new(kind, inventory.CountsByKind.GetValueOrDefault(kind), guidance, topic);

        return new([
            Entry(DomainDocumentReaders.RelationKind,
                "Typed PostgreSQL relations over external tables. ReadTable, composite keys, LeftJoin, missing rows, composed GroupBy, Sum and All.",
                DevelopmentMcpServer.ExternalPostgresTopic),
            Entry(TransitionDefinitionDocuments.Kind.Value,
                "Transition Assurance for offline execution and generated cases. Simulation for generated inputs."),
            Entry(Cohesive.Execution.InteractionContractDocuments.Kind.Value,
                "External HTTP requests, typed rejections and keyed recovery. BindIdempotentJson for transport. RequestEffect + DeliverFrom for durable PostgreSQL delivery.",
                DevelopmentMcpServer.ProviderTopic),
            Entry(ProcessDefinitionDocuments.Kind.Value,
                "Typed process composition and durable execution with a configured adapter.")
        ], inventory.Page.Items, inventory.Page.Total, inventory.Page.NextOffset);
    }
}

// Transport projection only. Domain validators and canonical documents retain semantic authority.
internal sealed class DevelopmentTools(SemanticWorkspace workspace, DevelopmentGuide guide)
{
    [McpServerTool(Name = "workspace", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Discover the exported semantic scope, exact snapshot, declared-source freshness, and definition identities. Start here; page with nextOffset.")]
    public WorkspaceResult<WorkspaceDiscovery> Workspace(int offset = 0, int limit = 20)
    {
        var inventory = Invoke(() => workspace.DescribeInventory(offset, limit));
        return new(inventory.SnapshotId, inventory.InputRevision, inventory.SemanticFingerprint,
            inventory.ChangedInputs, inventory.Limitations, WorkspaceDiscovery.From(inventory.Result));
    }

    readonly SdkLookup lookup = new();

    [McpServerTool(Name = "lookup", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Look up public C# signatures and summaries in locked and manifest-verified optional Cohesive packages. Add a package reference before using optional hits. Use a type, method, or Type.Method (e.g. PostgresPersistenceBindings.ReadTables, Identity, GroupBy). Returns package versions and related methods. Follow nextOffset to page. No application code executes.")]
    public WorkspaceResult<SdkSearch> Lookup(
        [StringLength(SdkLookup.MaxSymbolLength, MinimumLength = 1)] string symbol,
        string? expectedSnapshot = null,
        [Range(0, int.MaxValue), Description("Zero-based offset. Use nextOffset from the previous page.")] int offset = 0,
        [Range(1, SdkLookup.MaxLimit), Description("Exact matches per page (1–10).")] int limit = 6)
        => Invoke(() => workspace.InspectInputs(expectedSnapshot, SdkLookup.IsPackageInput,
            (revision, paths, open) => lookup.Find(revision, paths, open, symbol, offset, limit)));

    [McpServerTool(Name = "resolve", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find definition identities by identity, display name or owning source reference. Returns all matching candidates; never silently chooses an ambiguous name.")]
    public WorkspaceResult<WorkspacePage<WorkspaceSubject>> Resolve(string query, string expectedSnapshot, int offset = 0, int limit = 20)
        => Invoke(() => workspace.Resolve(query, expectedSnapshot, offset, limit));

    [McpServerTool(Name = "inspect", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read original domain semantics or explicitly scoped inspection projections and sourceMappings with optional repository-relative line spans by exact definition identity. pointer is an RFC 6901 path in the complete document; empty selects the root. Large values return child pointers. Child offset/limit and sourceOffset/sourceLimit page independently. Edit owning source, never this derived JSON.")]
    public WorkspaceResult<WorkspaceInspection> Inspect(string id, string expectedSnapshot, string pointer = "", int offset = 0, int limit = 20, int sourceOffset = 0, int sourceLimit = 20)
        => Invoke(() => workspace.Inspect(id, expectedSnapshot, pointer, offset, limit, sourceOffset, sourceLimit));

    [McpServerTool(Name = "check", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Validate exported documents with host-registered domain validators. Does not build source, prove runtime invariants, link external contracts, or validate target realization. Check changedInputs and domainValidationAvailable.")]
    public WorkspaceResult<WorkspacePage<JsonElement>> Check(string expectedSnapshot, int offset = 0, int limit = 20, int diagnosticOffset = 0)
    {
        var checkedWorkspace = Invoke(() => workspace.Check(expectedSnapshot, offset, limit, diagnosticOffset));
        // .NET 10 schema inference cannot serialize default ImmutableArray constructor parameters
        // in DocumentDiagnosticEvidence. Preserve the existing diagnostic wire contract as JSON here;
        // do not introduce a second diagnostic model merely to accommodate transport schema inference.
        var page = checkedWorkspace.Result;
        return new(checkedWorkspace.SnapshotId, checkedWorkspace.InputRevision, checkedWorkspace.SemanticFingerprint,
            checkedWorkspace.ChangedInputs, checkedWorkspace.Limitations,
            new([.. page.Items.Select(item => JsonSerializer.SerializeToElement(item, DiagnosticOptions))], page.Total, page.NextOffset));
    }

    static readonly JsonSerializerOptions DiagnosticOptions = StrictDocumentJson.CreateOptions();

    [McpServerTool(Name = "compare", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Compare current exported semantic fingerprints with a retained baseline snapshot. Reports additions, removals and document content changes; metadata-only changes are omitted. Four snapshots are retained. This is not compatibility analysis.")]
    public WorkspaceResult<WorkspaceComparison> Compare(string baselineSnapshot, string expectedSnapshot, int offset = 0, int limit = 20)
        => Invoke(() => workspace.Compare(baselineSnapshot, expectedSnapshot, offset, limit));

    [McpServerTool(Name = "learn", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Look up a runnable typed relation for externally owned PostgreSQL tables, ReadTable mappings, joins and grouped sums with topic=external-postgres. For external HTTP providers, idempotent requests and terminal rejections use topic=provider-requests. For durable delivery from persisted entity state use topic=entity-delivery. Omit topic for host guidance. No snapshot required.")]
    public DevelopmentGuide Learn(string? topic = null) => topic switch
    {
        null => guide,
        DevelopmentMcpServer.ExternalPostgresTopic => DevelopmentMcpServer.ExternalPostgresGuide,
        DevelopmentMcpServer.DeliveryTopic => DevelopmentMcpServer.DeliveryGuide,
        DevelopmentMcpServer.ProviderTopic => DevelopmentMcpServer.ProviderGuide,
        _ => throw new McpException($"Unknown learn topic '{topic}'. Available: {DevelopmentMcpServer.ExternalPostgresTopic}, {DevelopmentMcpServer.ProviderTopic}, {DevelopmentMcpServer.DeliveryTopic}.")
    };

    [McpServerTool(Name = "references", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find direct consumers of a definition identity in the expected snapshot. Expected is the authored exact reference; Available null means missing, and IsContentMatch verifies content; IsExactMatch also requires revision equality. Missing revisions are unknown, not stale. Review IncompleteDefinitions; this is not transitive impact or compatibility analysis.")]
    public WorkspaceResult<WorkspaceReferences> References(string id, string expectedSnapshot, int offset = 0, int limit = 20)
        => Invoke(() => workspace.References(id, expectedSnapshot, offset, limit));

    [McpServerTool(Name = "impact", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find potential transitive consumers with shortest evidence paths. maxDepth is 1–16; limit is 1–100. Cycles are suppressed. Inspect depthLimitReached, resultLimitReached, incompleteDefinitions and each edge's content/revision evidence. This is bounded reachability, not compatibility or runtime impact proof.")]
    public WorkspaceResult<WorkspaceImpact> Impact(string id, string expectedSnapshot, int maxDepth = 4, int limit = 20)
        => Invoke(() => workspace.Impact(id, expectedSnapshot, maxDepth, limit));

    [McpServerTool(Name = "compatibility", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Compare a portable api-contract in two exact snapshots under " + Cohesive.Api.ApiContractCompatibility.Policy + ". Default direction is existing clients to proposed server; reverse direction is explicit. Results are Compatible, Breaking or Unknown with structured findings. Does not prove behavior, security or generated-client compatibility. Endpoint additions and removals are interpreted directionally.")]
    public WorkspaceResult<JsonElement> Compatibility(string id, string baselineSnapshot, string expectedSnapshot,
        Cohesive.Api.ApiCompatibilityDirection direction = Cohesive.Api.ApiCompatibilityDirection.ExistingClientToProposedServer)
        => Invoke(() => workspace.CompareDocuments(id, baselineSnapshot, expectedSnapshot, (before, after) =>
            JsonSerializer.SerializeToElement(Cohesive.Api.ApiContractCompatibility.CompareDocuments(before, after, direction), DiagnosticOptions)));

    static T Invoke<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or KeyNotFoundException or IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or BadImageFormatException or System.Xml.XmlException)
        {
            // Expected local development failures must retain their repair instructions over MCP.
            throw new McpException(error.Message);
        }
    }
}
