using System.Collections.Immutable;
using Cohesive.Model;
using Cohesive.Relations.IR;
using Cohesive.Api.Services;
using System.Reflection;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.IR;
using Cohesive.Relations.Serialization;
using Cohesive.Semantics;
using Cohesive.Transitions.IR;
using ModelContextProtocol.Server;

namespace Cohesive.Adapters.Mcp.Development;

/// <summary>Host-owned, versioned development guidance, independent of any application snapshot.</summary>
/// <param name="Version">Exact guide revision supplied by its producer.</param>
/// <param name="Content">Human-readable authoring and tool guidance.</param>
public sealed record DevelopmentGuide(string Version, string Content);

/// <summary>Compact identity returned by the workspace listing. Inspect the ID for full attribution.</summary>
public sealed record WorkspaceIdentity(string Id, string Kind);

/// <summary>Composable stdio hosting over an explicitly configured semantic workspace.</summary>
public static class DevelopmentMcpServer
{
    internal static readonly string Version = typeof(DevelopmentMcpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    static readonly DevelopmentGuide DefaultGuide = LoadGuide("AuthoringGuide.md");

    internal static DevelopmentGuide Topic(string topic) => topic switch
    {
        "postgres-transactions" => Transactions,
        "machine-replay" => Replay,
        "query-export" => QueryExport,
        _ => throw new ArgumentException("Unknown SDK topic. Choose postgres-transactions, machine-replay or query-export.", nameof(topic))
    };

    static readonly DevelopmentGuide Transactions = LoadGuide("postgres-transactions.md");
    static readonly DevelopmentGuide Replay = LoadGuide("machine-replay.md");
    static readonly DevelopmentGuide QueryExport = LoadGuide("query-export.md");

    /// <summary>Creates the standalone server's conventional validator configuration.</summary>
    /// <param name="root">Repository root.</param>
    /// <param name="bundlePath">Repository-relative export path.</param>
    /// <returns>A workspace with domain-owned execution/relation validators and endpoint inspection readers.</returns>
    /// <exception cref="ArgumentException">The workspace paths are invalid.</exception>
    /// <remarks>Custom hosts may construct SemanticWorkspace directly with their own domain-owned validators.</remarks>
    public static SemanticWorkspace CreateDefaultWorkspace(string root, string bundlePath) => new(root, bundlePath,
        new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, DocumentValidationResult>>
        {
            [ServiceDefinitionDocuments.Kind] = document => ServiceDefinitionDocuments.ValidateAndProject(document, out _),
            [TransitionDefinitionDocuments.Kind] = TransitionDefinitionDocuments.Validate,
            [ProcessDefinitionDocuments.Kind] = ProcessDefinitionDocuments.Validate,
            [HostedQueryDefinitionDocuments.Kind] = HostedQueryDefinitionDocuments.Validate
        }, new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, IReadOnlyList<ExecutionDefinitionReference>>>
        {
            [ServiceDefinitionDocuments.Kind] = document => document.GetDefinition<ServiceDefinition>().GetDefinitionDependencies(),
            [ProcessDefinitionDocuments.Kind] = ReadProcessReferences,
            [HostedQueryDefinitionDocuments.Kind] = document => document.GetDefinition<Cohesive.Relations.IR.HostedQueryDefinition>().Dependencies.Select(d => d.Definition).ToArray(),
            [TransitionDefinitionDocuments.Kind] = _ => []
        }, DomainDocumentReaders.Readers, ReadContractReferences);

    /// <summary>Runs the same tools over a caller-configured workspace without loading plug-ins or application assemblies.</summary>
    /// <param name="workspace">Workspace owning validator policy and repository scope.</param>
    /// <param name="guide">Optional host-specific guidance; null uses the adapter's versioned guide.</param>
    /// <param name="cancellationToken">Stops the stdio session.</param>
    /// <returns>Completes when the client disconnects or cancellation ends the session.</returns>
    /// <exception cref="ArgumentNullException">The workspace is null.</exception>
    /// <exception cref="ArgumentException">The supplied guide version or content is empty.</exception>
    /// <exception cref="OperationCanceledException">The session is cancelled.</exception>
    /// <exception cref="IOException">Stdio transport fails.</exception>
    public static async Task RunAsync(SemanticWorkspace workspace, DevelopmentGuide? guide = null, CancellationToken cancellationToken = default)
    {
        var options = CreateOptions(workspace, guide);
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(cancellationToken);
    }

    internal static McpServerOptions CreateOptions(SemanticWorkspace workspace, DevelopmentGuide? guide = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        guide ??= DefaultGuide;
        ArgumentException.ThrowIfNullOrWhiteSpace(guide.Version);
        ArgumentException.ThrowIfNullOrWhiteSpace(guide.Content);
        var tools = new DevelopmentTools(workspace, guide);
        return new()
        {
            ServerInfo = new() { Name = "cohesive-development", Version = Version },
            ServerInstructions = "Use sdk(query) for C# signatures and enum values. Use learn(topic) for focused SDK examples without a snapshot. Use check(id) for one definition. Call workspace for exported semantics and retain snapshotId. Use inspect sourceMappings to locate declarations and references to find direct consumers and impact for bounded transitive evidence paths. Edit owning source and re-export. ChangedInputs means the model is stale. Use compatibility with both snapshots for directional portable HTTP/JSON contract findings. Read limitations; this server never edits IR or executes application code.",
            ToolCollection =
            [
                McpServerTool.Create(tools.Sdk), McpServerTool.Create(tools.Workspace), McpServerTool.Create(tools.Resolve),
                McpServerTool.Create(tools.Inspect), McpServerTool.Create(tools.Check),
                McpServerTool.Create(tools.Compare), McpServerTool.Create(tools.Learn), McpServerTool.Create(tools.References), McpServerTool.Create(tools.Impact), McpServerTool.Create(tools.Compatibility)
            ]
        };
    }

    static ImmutableArray<WorkspaceDocumentReference> ReadContractReferences(ExecutionDefinitionDocument document)
    {
        IEnumerable<ValueContract> contracts = document.Kind == TransitionDefinitionDocuments.Kind ? Transition(document.GetDefinition<TransitionDefinition>())
            : document.Kind == ProcessDefinitionDocuments.Kind ? Process(document.GetDefinition<ProcessDefinition>())
            : document.Kind == HostedQueryDefinitionDocuments.Kind ? Query(document.GetDefinition<HostedQueryDefinition>()) : [];
        var shapes = contracts.Where(c => c.Shape is not null).Select(c => c.Shape!.Value);
        if (document.Kind == ServiceDefinitionDocuments.Kind)
            shapes = shapes.Concat(document.GetDefinition<ServiceDefinition>().Operations.Select(o => o switch
            {
                ServiceTransitionOperation t => (QualifiedShapeId?)t.Entity,
                ServiceProcessEntityResultOperation r => r.Entity,
                _ => null
            }).OfType<QualifiedShapeId>());
        return [.. shapes.Distinct().Select(s => ShapeWorkspaceProjection.Identity(ShapeWorkspaceProjection.ShapeId(s)))];
        static IEnumerable<ValueContract> Transition(TransitionDefinition d) => [d.Input, d.Observation, d.Outcome];
        static IEnumerable<ValueContract> Process(ProcessDefinition d) => [d.Input, d.Result];
        static IEnumerable<ValueContract> Query(HostedQueryDefinition d) => [d.Input, d.Result];
    }

    static IReadOnlyList<ExecutionDefinitionReference> ReadProcessReferences(ExecutionDefinitionDocument document)
    {
        if (!ProcessDefinitionDocuments.Validate(document).IsValid)
            throw new InvalidOperationException("Process reference inspection requires valid domain semantics. Use check for diagnostics.");
        return document.GetDefinition<ProcessDefinition>().GetDefinitionDependencies();
    }

    static DevelopmentGuide LoadGuide(string resource)
    {
        using var reader = new StreamReader(typeof(DevelopmentMcpServer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing SDK guide {resource}."));
        return new(Version, reader.ReadToEnd());
    }
}
