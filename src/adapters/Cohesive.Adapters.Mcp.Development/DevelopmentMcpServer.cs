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
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cohesive.Adapters.Mcp.Development;

/// <summary>Host-owned, versioned development guidance, independent of any application snapshot.</summary>
/// <param name="Version">Exact guide revision supplied by its producer.</param>
/// <param name="Content">Human-readable authoring and tool guidance.</param>
public sealed record DevelopmentGuide(string Version, string Content);

/// <summary>Composable stdio hosting over an explicitly configured semantic workspace.</summary>
public static class DevelopmentMcpServer
{
    static readonly string Version = typeof(DevelopmentMcpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    internal const string ExternalPostgresTopic = "external-postgres";
    internal const string ProviderTopic = "provider-requests";
    internal const string DeliveryTopic = "entity-delivery";
    internal static readonly DevelopmentGuide DeliveryGuide = new(Version,
        "Use Cohesive.Adapters.Postgres.Integrations for PostgreSQL-backed requests. " +
        "Reference the package at your SDK version and restore before use. The host admits immutable input and stable keys. " +
        "RequestEffect derives eligibility from receipt transition guards. DeliverFrom claims due rows, recovers by key and records receipts. " +
        "Register the worker once with services.AddHostedService(_ => worker) in production. The provider must deduplicate and retain replies. " +
        "This .NET 10 console example uses a Microsoft.AspNetCore.App framework reference, a disposable PostgreSQL database (STUDIO_DB) and a simulated provider. " +
        "It drives the same worker manually to demonstrate recovery and dependent requests.\n\n```csharp\n" +
        ReadResource("EntityDelivery.cs") + "```");
    internal static readonly DevelopmentGuide ProviderGuide = new(Version,
        "Use Cohesive.Integrations for external keyed JSON commands. BindIdempotentJson checks the original key " +
        "before submitting. Declare Failure<T> for a terminal business rejection on both submit and lookup. " +
        "Transport errors, unmapped statuses and unreadable replies propagate. Keep the same key and payload " +
        "for recovery. For durable scheduling, reference Cohesive.Adapters.Postgres.Integrations. " +
        "If a mapped entity already stores the obligation, use RequestEffect and DeliverFrom (learn topic=entity-delivery). " +
        "Use PersistInPostgres for a standalone immutable intent. This transport example leaves persistence to the host.\n\n" +
        "Run this .NET 10 console program with Cohesive.Integrations installed. It prints Unsupported format twice " +
        "with one POST. The second call recovers the rejection by key.\n```csharp\n" + ReadResource("ProviderRequests.cs") + "```");
    static readonly DevelopmentGuide DefaultGuide = new(Version, ReadResource("AuthoringGuide.md"));
    internal static readonly DevelopmentGuide ExternalPostgresGuide = new(Version,
        "Typed relation over externally owned PostgreSQL tables. The writer owns the DDL. " +
        "ReadTable binds existing rows without creating or migrating tables. Set bounds for your actual workload.\n\n" +
        "On a disposable PostgreSQL database, have its owner run:\n```sql\n" + ReadResource("writer.sql") + "```\n" +
        "In a .NET 10 console project referencing Cohesive.Adapters.Postgres, use this Program.cs. " +
        "Set METER_DATABASE to its Npgsql connection string and run dotnet run -- 7. " +
        "Expected: [{\"MeterId\":1}].\n```csharp\n" + ReadResource("ExternalPostgres.cs") + "```");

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
        // Positional record fields are required by the advertised schema even when nullable.
        // Keep nulls on the wire, including the last page's nextOffset.
        var serializer = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };
        McpServerTool Tool(Delegate method) => McpServerTool.Create(method, new() { SerializerOptions = serializer });

        return new()
        {
            ServerInfo = new() { Name = "cohesive-development", Version = Version },
            ServerInstructions = "Use learn for host guidance and runnable authoring examples without a snapshot. Call workspace for exported semantics and retain snapshotId. Use inspect sourceMappings to locate declarations and references to find direct consumers and impact for bounded transitive evidence paths. Edit owning source and re-export. ChangedInputs means the model is stale. Use compatibility with both snapshots for directional portable HTTP/JSON contract findings. Read limitations; this server never edits IR or executes application code.",
            ToolCollection =
            [
                Tool(tools.Workspace), Tool(tools.Lookup), Tool(tools.Resolve),
                Tool(tools.Inspect), Tool(tools.Check),
                Tool(tools.Compare), Tool(tools.Learn), Tool(tools.References), Tool(tools.Impact), Tool(tools.Compatibility)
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

    static string ReadResource(string name)
    {
        using var reader = new StreamReader(typeof(DevelopmentMcpServer).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }
}
