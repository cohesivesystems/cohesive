using System.ComponentModel;
using System.Text.Json;
using Cohesive.Model.Serialization;
using Cohesive.Semantics;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Cohesive.Adapters.Mcp.Development;

// Transport projection only. Domain validators and canonical documents retain semantic authority.
internal sealed class DevelopmentTools(SemanticWorkspace workspace, DevelopmentGuide guide)
{
    [McpServerTool(Name = "sdk", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Look up public C# SDK signatures before writing reflection code. Exact short type, member or Type.Member, e.g. PostgresLocalTransition.ApplyAsync, PrepareTransition, TransitionOutcomeDisposition. Includes overloads and enum values. Server build, not project-specific. No snapshot. Page with nextOffset (limit 1-20).")]
    public SdkMatches Sdk(string query, int offset = 0, int limit = 6)
        => Invoke(() => SdkSignatures.Find(query, offset, limit));

    [McpServerTool(Name = "workspace", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Start here for snapshotId, freshness and compact id/kind pairs. Pass expectedSnapshot with nextOffset when paging. Use resolve for names, fingerprints and sources or inspect for one exact id.")]
    public WorkspaceResult<WorkspacePage<WorkspaceIdentity>> Workspace(int offset = 0, int limit = 20, string? expectedSnapshot = null)
    {
        var discovery = Invoke(() => workspace.Describe(offset, limit, expectedSnapshot));
        return ProjectPage(discovery, static subject => new WorkspaceIdentity(subject.Id, subject.Kind));
    }

    [McpServerTool(Name = "resolve", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find definition identities by identity, display name or owning source reference. Returns all matching candidates; never silently chooses an ambiguous name.")]
    public WorkspaceResult<WorkspacePage<WorkspaceSubject>> Resolve(string query, string expectedSnapshot, int offset = 0, int limit = 20)
        => Invoke(() => workspace.Resolve(query, expectedSnapshot, offset, limit));

    [McpServerTool(Name = "inspect", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read original domain semantics or explicitly scoped inspection projections and sourceMappings with optional repository-relative line spans by exact definition identity. pointer is an RFC 6901 path in the complete document; empty selects the root. Large values return child pointers. Child offset/limit and sourceOffset/sourceLimit page independently. Edit owning source, never this derived JSON.")]
    public WorkspaceResult<WorkspaceInspection> Inspect(string id, string expectedSnapshot, string pointer = "", int offset = 0, int limit = 20, int sourceOffset = 0, int sourceLimit = 20)
        => Invoke(() => workspace.Inspect(id, expectedSnapshot, pointer, offset, limit, sourceOffset, sourceLimit));

    [McpServerTool(Name = "check", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Validate one exported definition by exact id or omit id to page through all documents. Does not build source, prove runtime invariants, link external contracts, or validate target realization. Check changedInputs and domainValidationAvailable.")]
    public WorkspaceResult<WorkspacePage<JsonElement>> Check(string expectedSnapshot, int offset = 0, int limit = 20, int diagnosticOffset = 0, string? id = null)
    {
        var checkedWorkspace = Invoke(() => workspace.Check(expectedSnapshot, offset, limit, diagnosticOffset, id));
        // .NET 10 schema inference cannot serialize default ImmutableArray constructor parameters
        // in DocumentDiagnosticEvidence. Preserve the existing diagnostic wire contract as JSON here;
        // do not introduce a second diagnostic model merely to accommodate transport schema inference.
        return ProjectPage(checkedWorkspace, static item => JsonSerializer.SerializeToElement(item, DiagnosticOptions));
    }

    static WorkspaceResult<WorkspacePage<TResult>> ProjectPage<T, TResult>(
        WorkspaceResult<WorkspacePage<T>> workspacePage, Func<T, TResult> project)
    {
        var page = workspacePage.Result;
        return new(workspacePage.SnapshotId, workspacePage.InputRevision, workspacePage.SemanticFingerprint,
            workspacePage.ChangedInputs, workspacePage.Limitations,
            new([.. page.Items.Select(project)], page.Total, page.NextOffset));
    }

    static readonly JsonSerializerOptions DiagnosticOptions = StrictDocumentJson.CreateOptions();

    [McpServerTool(Name = "compare", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Compare current exported semantic fingerprints with a retained baseline snapshot. Reports additions, removals and document content changes; metadata-only changes are omitted. Four snapshots are retained. This is not compatibility analysis.")]
    public WorkspaceResult<WorkspaceComparison> Compare(string baselineSnapshot, string expectedSnapshot, int offset = 0, int limit = 20)
        => Invoke(() => workspace.Compare(baselineSnapshot, expectedSnapshot, offset, limit));

    [McpServerTool(Name = "learn", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read a short SDK example by topic: postgres-transactions (atomic writes and rollback), machine-replay (NoChange and machine coverage), query-export (query discovery). Omit topic for host guidance. No snapshot required. Verify versions against the application.")]
    public DevelopmentGuide Learn(string? topic = null) => topic is null ? guide : Invoke(() => DevelopmentMcpServer.Topic(topic));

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
            or KeyNotFoundException or IOException or UnauthorizedAccessException or JsonException)
        {
            // Expected local development failures must retain their repair instructions over MCP.
            throw new McpException(error.Message);
        }
    }
}
