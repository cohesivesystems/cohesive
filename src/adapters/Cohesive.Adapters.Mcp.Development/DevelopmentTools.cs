using Cohesive.Sdk.Discovery;
using System.Collections.Immutable;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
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

// Identities are enough to page and inspect. Keep provenance opt-in for broad discovery.
internal sealed record WorkspaceEntry(string Id, string Kind, string? DisplayName)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Fingerprint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    public static WorkspaceEntry From(WorkspaceSubject subject, bool full) =>
        new(subject.Id, subject.Kind, full || subject.DisplayName != subject.Id ? subject.DisplayName : null)
        {
            Fingerprint = full ? subject.Fingerprint : null,
            Source = full ? subject.Source : null
        };
}

internal sealed record WorkspaceDiscovery(
    ImmutableArray<AuthoringCapability> AuthoringCapabilities,
    ImmutableArray<WorkspaceEntry> Items, int Total, int? NextOffset)
{
    public static WorkspaceDiscovery From(WorkspaceInventory inventory, bool full)
    {
        AuthoringCapability Entry(string kind, string guidance, string? topic = null)
            => new(kind, inventory.CountsByKind.GetValueOrDefault(kind), guidance, topic);

        return new([
            Entry(DomainDocumentReaders.RelationKind,
                $"PostgreSQL LeftJoin and GroupBy. Nested indexes via {SdkCatalog.RootedView}.",
                SdkCatalog.ExternalPostgres),
            Entry(TransitionDefinitionDocuments.Kind.Value,
                "Requires for guards. See caller-authorization and assurance.",
                SdkCatalog.TransitionAdmission),
            Entry(Cohesive.Execution.InteractionContractDocuments.Kind.Value,
                "BindIdempotentJson for HTTP. RequestEffect + DeliverFrom for a durable worker.",
                SdkCatalog.ProviderRequests),
            Entry(ProcessDefinitionDocuments.Kind.Value,
                "Resume durable work. See processes for compensation and cancellation.",
                SdkCatalog.DurableExecution),
            Entry(Cohesive.Api.Services.ServiceDefinitionDocuments.Kind.Value,
                "Subjects + BindAtomic for atomic commands, creation and protected reads in an existing host.",
                SdkCatalog.AtomicService)
        ], [.. inventory.Page.Items.Select(subject => WorkspaceEntry.From(subject, full))],
            inventory.Page.Total, inventory.Page.NextOffset);
    }
}

// Transport projection only. Domain validators and canonical documents retain semantic authority.
internal sealed class DevelopmentTools(SemanticWorkspace workspace, DevelopmentGuide guide)
{
    [McpServerTool(Name = "workspace", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Discover the exported semantic scope, exact snapshot, declared-source freshness, and definition identities. Use kind to narrow the page, then nextOffset with the same kind.")]
    public WorkspaceResult<WorkspaceDiscovery> Workspace(
        [Range(0, int.MaxValue)] int offset = 0, [Range(1, 100)] int limit = 10,
        [Description("Include each subject's fingerprint and source. Use resolve for a single identity.")] bool full = false,
        [Description("Exact exported kind, e.g. transition, service, interaction, process, entity-state or relation-query. Counts stay global.")] string? kind = null)
    {
        var inventory = Invoke(() => workspace.DescribeInventory(kind, offset, limit));
        return new(inventory.SnapshotId, inventory.InputRevision, inventory.SemanticFingerprint,
            inventory.ChangedInputs, inventory.Limitations, WorkspaceDiscovery.From(inventory.Result, full));
    }

    readonly SdkLookup lookup = new();

    [McpServerTool(Name = "lookup_many", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Compact verified signatures for 1–8 distinct symbols. Ten hits each. Follow nextOffset only for unfinished symbols. GuidanceIndex is zero-based. Optional packages require a reference. Use lookup with detailed=true for summaries.")]
    public WorkspaceResult<SignatureBatch> LookupMany(string[] symbols, string? expectedSnapshot = null,
        [Range(0, int.MaxValue)] int offset = 0)
        => Invoke(() => workspace.InspectInputs(expectedSnapshot, SdkLookup.IsPackageInput,
            (revision, paths, open) => lookup.FindMany(revision, paths, open, symbols, offset)));

    [McpServerTool(Name = "lookup", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Compact verified C# signatures for Type, Method or Type.Method. Use lookup_many for multiple symbols. Set detailed=true for summaries and related methods. Optional hits require a reference. Follow nextOffset.")]
    public WorkspaceResult<SdkSearch> Lookup(
        [StringLength(SdkLookup.MaxSymbolLength, MinimumLength = 1)] string symbol,
        string? expectedSnapshot = null,
        [Range(0, int.MaxValue), Description("Zero-based offset. Use nextOffset from the previous page.")] int offset = 0,
        [Range(1, SdkLookup.MaxLimit), Description("Exact matches per page (1–10).")] int limit = 6, bool detailed = false)
        => Invoke(() => workspace.InspectInputs(expectedSnapshot, SdkLookup.IsPackageInput,
            (revision, paths, open) => lookup.Find(revision, paths, open, symbol, offset, limit, detailed)));

    [McpServerTool(Name = "trace_post", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Trace an exact POST route template to its atomic process graph, rollback and response rules. Use workspace first for expectedSnapshot. Graph edges are possible paths, not observed execution.")]
    public WorkspaceResult<JsonElement> TracePost(string route, string expectedSnapshot) => Invoke(() =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSnapshot);
        return AtomicPostTrace.Read(workspace, route, expectedSnapshot);
    });

    [McpServerTool(Name = "resolve", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find definition identities by identity, display name or owning source reference. Returns all matching candidates; never silently chooses an ambiguous name.")]
    public WorkspaceResult<WorkspacePage<WorkspaceSubject>> Resolve(string query, string expectedSnapshot, int offset = 0, int limit = 20)
        => Invoke(() => workspace.Resolve(query, expectedSnapshot, offset, limit));

    [McpServerTool(Name = "explain", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Summarize one exact id, its exported behavior, consumers, sources and freshness. Follow nextOffset with the same snapshot or use inspect for omitted details.")]
    public ExplanationPage Explain(string id, string expectedSnapshot, [Range(0, int.MaxValue)] int offset = 0,
        [Range(1024, WorkspaceExplanation.MaximumBytes)] int bytes = WorkspaceExplanation.DefaultBytes)
        => Invoke(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedSnapshot);
            return WorkspaceExplanation.Explain(workspace, id, expectedSnapshot, offset, bytes);
        });

    [McpServerTool(Name = "inspect", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read original domain semantics or explicitly scoped inspection projections and sourceMappings with optional repository-relative line spans by exact definition identity. pointer is an RFC 6901 path in the complete document; empty selects the root. Large values return child pointers. Child offset/limit and sourceOffset/sourceLimit page independently. Edit owning source, never this derived JSON.")]
    public WorkspaceResult<WorkspaceInspection> Inspect(string id, string expectedSnapshot, string pointer = "", int offset = 0, int limit = 20, int sourceOffset = 0, int sourceLimit = 20)
        => Invoke(() => workspace.Inspect(id, expectedSnapshot, pointer, offset, limit, sourceOffset, sourceLimit));

    [McpServerTool(Name = "check", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Validate one exact exported id or a page of documents with host-registered domain validators. Does not build source, prove runtime invariants, link external contracts, or validate target realization. Check changedInputs and domainValidationAvailable.")]
    public WorkspaceResult<WorkspacePage<JsonElement>> Check(string expectedSnapshot, int offset = 0, int limit = 20, int diagnosticOffset = 0, string? id = null)
    {
        var checkedWorkspace = Invoke(() => workspace.Check(expectedSnapshot, id, offset, limit, diagnosticOffset));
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

    [McpServerTool(Name = "publication", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Inspect live committed PostgreSQL publication state, generation, target, pending queues and capture sources. Omit id for the configured publication. Counts cap at 1000. Supply source table and key (page or foreign key) together to explain current routing and pending work.")]
    public async Task<Cohesive.Adapters.Postgres.PublicationRuntime> Publication(string? id = null,
        string? source = null, string? key = null, CancellationToken ct = default)
    {
        try { return await PublicationInspection.ReadAsync(id, source, key, ct); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw new McpException(error.Message);
        }
    }

    [McpServerTool(Name = "cloning", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Check PostgreSQL CREATEDB, template access and blockers for cloning the configured database for tests. Read only.")]
    public async Task<ClonePrerequisites> Cloning(CancellationToken ct = default)
    {
        try { return await DatabasePerformance.CloningAsync(ct); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            throw new McpException(error.Message);
        }
    }

    [McpServerTool(Name = "performance", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read cumulative live PostgreSQL table scan counters and index usage for an exported relation. Supply a text column for a generic equality plan without executing the lookup.")]
    public async Task<DatabasePerformance> Performance(string relation, string? column = null, CancellationToken ct = default)
    {
        try { return await DatabasePerformance.ReadAsync(relation, column, ct); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            throw new McpException(error.Message);
        }
    }

    [McpServerTool(Name = "navigate", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find starter source routes, handlers, relation queries, publication bindings and host registration by keywords or literal route with compact source excerpts. Omit query for inventory.")]
    public ApplicationPage Navigate(string? query = null, int offset = 0)
        => Invoke(() => ApplicationNavigation.Read(query, offset));

    [McpServerTool(Name = "database", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Inspect the starting PostgreSQL schema and fixture rows offline. No arguments lists names. Use qualified or unique short relation names for columns, triggers, constraints, indexes or view SQL, or fixture for sample data. No live changes.")]
    public DatabasePage Database(string? relation = null, string? fixture = null, int offset = 0, string? expectedSnapshot = null)
        => Invoke(() => DatabaseInspection.Read(relation, fixture, offset, expectedSnapshot));

    [McpServerTool(Name = "learn", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Use example for one SDK snippet. Names grouped together are aliases for the same code. Preview a topic or search by query. Use full=true with a topic for the entire runnable guide. Omit all for host guidance.")]
    public DevelopmentGuide Learn(string? topic = null, string? query = null, bool full = false,
        [Description("One API name such as Subjects, PointRead, RequestEffect, DeliverFrom, BindIdempotentJson or GroupBy. Can be used alone.")] string? example = null) =>
        topic is null && query is null && example is null
            ? guide
            : Invoke(() => DevelopmentMcpServer.Learn(topic, query, full, example));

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
