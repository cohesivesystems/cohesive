using System.Reflection;

namespace Cohesive.Sdk.Discovery;

// Each entry points to a package and a decision an author needs to make.
// Examples are embedded from their tested sources, never read from user paths.
internal sealed record Capability(string Topic, string Package, string Summary, string Terms,
    string Details, string? Source = null, string? Setup = null)
{
    internal string Card => $"{Topic} ({Package}) — {Summary}";

    internal string Guide()
    {
        var text = SdkCatalog.ServiceContext(Topic) is { } context
            ? $"{Card}\n\n{context}\n\n{SdkCatalog.ServiceExample(Topic)}\n\n## {Topic}\n\n{Details}"
            : Card + "\n\n" + Details;
        if (Setup is not null) text += "\n\n```sql\n" + SdkCatalog.Read(Setup) + "\n```";
        if (Source is not null) text += "\n\n```csharp\n" + SdkCatalog.Read(Source) + "\n```";
        return text;
    }
}

internal static class SdkCatalog
{
    internal const string Capture = "typed-capture";
    internal const string ExternalPostgres = "external-postgres";
    internal const string ProviderRequests = "provider-requests";
    internal const string RootedView = "rooted-view";
    internal const string DurableExecution = "durable-execution";
    internal const string TransitionAdmission = "transition-admission";
    internal const string AtomicPost = "atomic-post";
    internal const string AtomicService = "atomic-service";
    internal const string Delivery = "entity-delivery";

    internal static readonly string Version = typeof(SdkCatalog).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    internal static readonly IReadOnlyList<Capability> Topics = Array.AsReadOnly<Capability>(
    [
        new(Delivery, "Cohesive.Adapters.Postgres.Integrations",
            "Deliver durable HTTP requests from persisted entity state with RequestEffect and DeliverFrom.",
            "recover recovery lost replies reply retry retries worker external provider idempotent background scheduling PostgresDeliveryOptions RequestTimeout RetryAfter MaximumRetryDelay outstanding lease",
            "Use Requires for eligibility. Only pass outstanding for a direct Boolean intent field. Bind handles in DeliverFrom, then AddHostedService. " +
            "Set RequestTimeout alone or allow RetryAfter at least 250 ms longer. Keep inputs and keys stable. Providers must deduplicate and retain results.\n\n" +
            "For a separate immutable intent use PersistInPostgres. " +
            "Use a .NET 10 console project with a Microsoft.AspNetCore.App framework reference and the listed package. Set STUDIO_DB to a disposable PostgreSQL database. This studio demo drives the worker manually and simulates a lost reply before a dependent request.",
            "EntityDelivery.cs"),
        new(ProviderRequests, "Cohesive.Integrations",
            "Call an external HTTP provider with typed rejection and keyed recovery using BindIdempotentJson.",
            "API JSON command requests idempotent client duplicate retries",
            "Check the original key before submitting. Declare Failure<T> for terminal rejection on both lookup and submit. Reuse the key and payload after transport errors or unreadable replies. For durable scheduling see entity-delivery.\n\n" +
            "Run in a .NET 10 console app with the listed package. It prints Unsupported format twice with one POST.",
            "ProviderRequests.cs"),
        new(ExternalPostgres, "Cohesive.Adapters.Postgres",
            "Query external PostgreSQL tables with ReadTable, composite keys, LeftJoin, GroupBy, Sum and All.",
            "aggregation SQL filter missing rows LINQ relation sort joins grouping",
            "The writer owns the schema. ReadTable binds existing rows without migrating tables. Set bounds for the workload. " +
            "Run the SQL on disposable PostgreSQL. Use the C# in a .NET 10 console app referencing the listed package. Set METER_DATABASE to its connection string and run dotnet run -- 7. Expect [{\"MeterId\":1}].",
            "ExternalPostgres.cs", "writer.sql"),
        new(RootedView, "Cohesive.Adapters.Postgres",
            "Maintain a nested document index with PostgresRootedView and order children by sequence.",
            "collection OrderBy child move parent roots backfill", Read("rooted-view.md")),
        new(TransitionAdmission, "Cohesive.Transitions",
            "Reject a command without changing state using Requires for transition admission.",
            "precondition guard rejected business rule", Read("transition-admission.md")),
        new("caller-authorization", "Cohesive.Adapters.AspNet",
            "Authorize a caller at the HTTP boundary and enforce service grants.",
            "permission actor scope policy ASP.NET forbidden", Read("caller-authorization.md")),
        new(AtomicPost, "Cohesive.Adapters.Postgres.Services",
            "Process.Atomic with ProcessQuery.Match, PrepareAtomic and MapAtomicPost.",
            "single endpoint lambda HTTP command query rollback response",
            "Use a .NET 10 Web project with Cohesive.Adapters.Postgres.Services, Cohesive.Adapters.AspNet and " +
            "Cohesive.Analyzers (OutputItemType=Analyzer, ReferenceOutputAssembly=false) at the same version. " +
            "Run the SQL once on disposable PostgreSQL. Set PASS_DATABASE to its connection string. " +
            "Save cohesive example atomic-post as Program.cs and run dotnet run. " +
            "POST http://127.0.0.1:5087/passes/blue/check-in returns 200 then 409 on reuse. Code red is ambiguous (409). " +
            "An unknown code returns 404. Demo only. Fixed actor and stable codes. " +
            "Admission denial returns an empty 403. Customize with a host filter. " +
            "OnSuccess reads after commit.",
            "AtomicPost.cs", "passes.sql"),
        new(AtomicService, "Cohesive.Adapters.Postgres.Services",
            "Atomic commands and protected reads. CreatesFrom, Storage.Postgres, Subjects, PostAs, ParticipantGrant, TryTransition, GetMany, AddPostgresPartition.",
            "service composition group routes existing endpoints transactional creation create insert repository repositories mapping persistence process BindAtomic existing host incremental adoption ForServices AddCohesiveServices endpoint endpoints status GET POST authorization grants " +
            "200 202 204 Ok Accepted NoContent status codes initialForPartition PointRead absent singleton site settings missing lock row AddPostgresPartition InitializePartitionAsync initialize partition startup seed required row defaults tenant bootstrap handle rejected transition rejection outcome refusal continue idempotent collection collections list results array query membership PostgresMembershipDirectory IActorCommand ApproveCard approval approve participant second separation duties",
            "Existing host? Reuse one data source and transaction owner. " +
            "Pass the API binding and persistence.ForServices() to AddCohesiveServices, then call MapServicesAsync<CardApi>(). No root ApplicationModel is required.\n\n" +
            "Every resource needs the exact logical string field named by the identity policy, including JSON aliases. The database column can differ.\n\n" +
            "For required rows, map initialForPartition and call AddPostgresPartition(site) on each host. See snippet AddPostgresPartition. Migrate before starting the host.\n\nIssue a library card and spend one credit in the same PostgreSQL transaction. Lock the existing member before checking for a card so retries can reuse it. " +
            "PointRead may return no entity. Guard the row or supply a default such as card.Entity?.Active ?? false. Use Transition when rejection must abort. In an atomic Process, assign the result of TryTransition to a local even when both outcomes share a response. A rejection requiring a commit still aborts. " +
            "Issue returns Accepted (202). Suspend returns Suspended (204) from the same enum. The transition returns false for an inactive card. A repeat still succeeds without a second write. Missing subjects and storage errors still abort, so check existence separately.\n\n" +
            "One POST can map .Ok(Result.Done).Accepted(Result.Pending). Return explicit enum members. Only Ok runs the typed post-commit view.\n\n" +
            "GetMany binds an entity filter and projection or a typed collection query. Pass the binding policy for automatic scope filtering. " +
            "Results inherit the service revision and limits (10,000 rows and 16 MiB by default). Override maximumRows or maximumBytes per operation. Exceeding a limit returns HTTP 422 without partial results.\n\n" +
            "Use snippet PostAs for the binding with IActorCommand and PostgresMembershipDirectory, and ApproveCard for the Process. ParticipantGrant.On checks a distinct user from the locked row at the selected transition. Return earlier for an accepted replay that needs only current caller authorization. The separate ApprovalApi below is constructed but not hosted.\n\n" +
            "For external work after commit see entity-delivery. For individual existing-row updates see postgres-transactions.\n\n" +
            "Use a .NET 10 Web project with Cohesive.Adapters.Postgres.Services, Cohesive.Adapters.AspNet and Cohesive.Analyzers (process generator) at matching versions. " +
            "Replace Program.cs with this source. Set LIBRARY_DB to a disposable database with schema creation rights and run dotnet run. " +
            "Run dotnet run -- --existing-host to exercise incremental registration with the same checks. " +
            "Two loopback hosts use fixed demo identities. Expect Library checks passed.",
            "AtomicService.cs"),
        new("postgres-transactions", "Cohesive.Adapters.Postgres",
            "Apply transitions atomically with InTransactionAsync and PrepareTransition.",
            "database PostgreSQL transaction rollback commit multiple rows locks receipt PrepareStateOnlyTransition", Read("postgres-transactions.md")),
        new("machine-replay", "Cohesive.Transitions",
            "Handle repeated actions in a state machine using NoChange.",
            "status lifecycle retry duplicate edge transition", Read("machine-replay.md")),
        new("query-export", "Cohesive.Relations",
            "Export registered relations with QueryModel.Definition.",
            "catalog query metadata inspection", Read("query-export.md")),
        new("assurance", "Cohesive.Transitions.Assurance",
            "Test transitions offline and generate cases with TransitionAssurance.",
            "testing tests verification invariants property boundaries machine sequences",
            "Prepare the transition once with TransitionAssurance.Prepare. Use Execute with an explicit starting state and activation identity. Check result.IsAccepted and result.Kind separately from result.State and result.Outcome. An accepted command can return false. See the runnable example in the Assurance package README. Call EnsureGenerationSupported before GenerateCases. For command sequences see ForSequences and SelectSequences."),
        new(DurableExecution, "Cohesive.Adapters.DurableTask",
            "Resume a workflow after a crash with durable execution on Azure Durable Task.",
            "restart recovery replay scheduler process checkpoint orchestration", Read("durable-execution.md")),
        new("processes", "Cohesive.Processes",
            "Compensate a failed payment or cancel a shipment with confirmed receipts using process.Scope.",
            "saga effects compensation failure cancellation reverse unwind", Read("processes.md")),
        new("validation", "Cohesive",
            "Validate typed inputs with InputValidator.",
            "request body DTO constraints attributes required length validation",
            "Use InputValidator.Create() for reusable type-level constraints before invoking domain behavior. Keep business rejection on transitions. Use a prepared validator for repeated calls and check validation diagnostics."),
        new("http-api", "Cohesive.Adapters.AspNet",
            "Bind an HTTP endpoint to an entity transition with FromBody.",
            "API route JSON DTO validation rejection ASP.NET",
            "Use FromBody() when the DTO already matches the transition input. Use FromBody<TBody>((ctx, body) => input) when the route supplies additional data. Classify invalid input separately from a domain conflict. For commands and reads on the same service see atomic-service."),
        new(Capture, "Cohesive.Adapters.Postgres",
            "Publish per-input query results with PostgresPerInputIndex, WatchMapped and WatchMappedThrough.",
            "Elasticsearch search cutover capture mutable owner indirect changes view dependencies trigger CDC alias " +
            "direct writers rebuild publish publication ElasticPerInputDocuments PrepareIndex DefinePerInput PublishOnDemand " +
            "PublicationOutbox StageAsync ReadByTableAsync TryParseTraceparent traceparent FromHeaders IsSampled ExecuteTaggedAsync PublicationTag PublicationScanMeter AssertExportRetries WaitUntilReadyAsync WaitForDeliveryAsync scan entries CaptureContext PublicationContext ElasticPublicationFixture publication test fixture template cohesive-publication-test AssertDelivery ObservePublication telemetry tracing lag retries acknowledgement outbox",
            "Use Materialization.DefinePerInput(id, query). Declare Route<T>(row => row.Key) only for direct " +
            "sources whose input key cannot be inferred. Call PrepareIndex(reader, inputs, target) with the prepared " +
            "PostgreSQL reader, complete baseline keys and a generation-aware target such as ElasticPerInputDocuments.\n\n" +
            "WatchMapped uses stored input keys. WatchMappedThrough registers the owner too. Omit its selector only " +
            "for a single proven inner join to the mapped identity. For repeated uses, assert the same equality covers every use. " +
            "Name the physical identity if the view renames it. Startup resolves ordinary single-layer view dependencies. " +
            "Keys must be non-null text and the owner unique. Verify projections preserve values. For unsupported shapes " +
            "use Watch and WatchThroughMutable with explicit physical writers. Changed bindings require a fresh baseline. " +
            "Host the index once. For explicit cutover call PublishOnDemand with a transient retry predicate before startup, " +
            "then RequestPublicationAsync. Serve source reads until StatusAsync reports Active > 0. " +
            "ObservePublication reads optional edit context in the page snapshot and enqueues an active replacement " +
            "receipt with lag and retries in the claim transaction. Use PublicationTag.FromHeaders with ExecuteTaggedAsync for a validated " +
            "transactional write and context.IsSampled() to select trace fields. See snippets CaptureContext, ExecuteTaggedAsync " +
            "PublicationOutbox and ElasticPublicationFixture for writes, durable HTTP 204 export, readiness and per-table scan costs.",
            "VenueCapture.cs"),
        new("materialization", "Cohesive.Adapters.Postgres",
            "Maintain a persisted view asynchronously with MaterializeAsyncRows.",
            "materialized projection async incremental worker checkpoint backfill PostgreSQL",
            "Define the typed relation and its output key first. Bind its source tables and partition, then select PostgreSQL maintenance. Verify the initial publication and updates to affected keys, including deletes.")
    ]);

    // Only expand a related guide when the author asks for the topic. Indexes and metadata stay small.
    internal static string? ServiceContext(string topic) => topic switch
    {
        TransitionAdmission => "Requires guards one transition. Use TryTransition to handle a rejection in an atomic Process. When a command must read another entity or create a record, put those steps in an atomic Process and bind it to the API.",
        "postgres-transactions" => "HTTP commands can use an atomic Process.",
        ProviderRequests or Delivery => "For asynchronous work, commit intent and a stable key in the command. Deliver after commit with entity-delivery.",
        _ => null
    };

    internal const string ServiceHint = "See atomic-service (Subjects, BindAtomic, ForServices, TryTransition, GetMany). PostAs covers ParticipantGrant.";

    // Region names come from the compiled examples. Resolve only this catalog, never a user path.
    internal sealed record Example(string Topic, string Name, string Guidance, params string[] Aliases)
    {
        internal string Label => Aliases.Length == 0 ? Name : $"{Name} (also {string.Join(", ", Aliases)})";
        string Hint => Aliases.Length == 0 ? Guidance : $"One snippet: {Label}. {Guidance}";
        internal string Snippet => $"{Get(Topic).Card}\n{Hint}\n{Code}";
        internal string Code => Excerpt(Read(Get(Topic).Source
            ?? throw new InvalidOperationException($"No example source for {Topic}.")), Name);
    }

    internal static string ExampleList(string? topic = null) =>
        string.Join(", ", Examples.Where(e => topic is null || e.Topic == topic).Select(e => e.Label));

    internal static readonly IReadOnlyList<Example> Examples = Array.AsReadOnly<Example>(
    [
        new(Capture, "PublicationOutbox", "Stage JSON in the claim transaction. HTTP 204 acknowledges delivery. Permanent 4xx responses park the row for review."),
        new(Capture, "ExecuteTaggedAsync", "Validate traceparent with PublicationTag.FromHeaders and run a tagged command in an owned transaction."),
        new(Capture, "CaptureContext", "Capture transaction settings for direct and indirect changes without custom triggers."),
        new(Capture, "ElasticPublicationFixture", PublicationTemplate),
        new(Capture, "ObservePublication", "Associate an edit with the active page and enqueue a receipt for independent export."),
        new(Capture, "WatchMapped", "Bind a direct page key through the prepared reader. Register each source once."),
        new(Capture, "WatchMappedThrough", "The parent carries the page key. For a single proven join to its identity the selector is optional."),
        new(AtomicService, "PostAs",
            "POST {} on a literal route needs no DTO or converter: .PostAs(\"close\", \"/desk/close\", close, caller => new Close(caller.Id), requireEmptyObject: true). Omit the flag to ignore extra fields. See snippet ApproveCard.",
            "ParticipantGrant", "IActorCommand", "PostgresMembershipDirectory"),
        new(AtomicService, "ApproveCard", "Process for PostAs. Returning before the guarded transition skips the participant check. This library permits any authorized approver to replay."),
        new(AtomicService, "Subjects", "Ok (200) projects a view. Accepted (202) can share that POST. NoContent (204) stands alone."),
        new(AtomicService, "TryTransition", "Transition aborts on rejection. To handle a non-writing refusal in an atomic Process use TryTransition or pass onRejection: TransitionRejection.ReturnOutcome to Transition. The local is the declared outcome itself. For a Boolean, test if (!changed) directly. Earlier writes can commit on success.", "Transition", "ProcessContext.Transition", "ProcessContext.TryTransition"),
        new(AtomicService, "GetMany", "List entities with a read grant. GetMany adds the scope filter from the same access policy passed to BindAtomic. Supply the business filter and projection."),
        new(AtomicPost, "Process.Atomic", "Strict refusal rolls back."),
        new(AtomicPost, "PrepareAtomic", "Scope and grants."),
        new(AtomicPost, "MapAtomicPost", "Read after commit."),
        new(AtomicService, "UseStartupReadiness", "Opt into transient startup retries separately. After routing and authorization, gate requests until all hosted startup steps finish. Only allow independent GET or HEAD reads during startup.", "StartupReadPolicy", "AllowDuringStartup"),
        new(AtomicService, "initialForPartition", "Use the trusted partition key for each initial row. Then register AddPostgresPartition(key) before host startup."),
        new(AtomicService, "AddPostgresPartition", "See snippet initialForPartition for the mapping and call AddPostgresPartition(key) with one store. Startup inserts absent rows and preserves existing values. Use p.Ensure for extra rows or registration.InitializePartitionAsync(key) for explicit startup. See snippet UseStartupReadiness for independent reads.", "InitializePartitionAsync", "PostgresPartitionInitialization.Ensure"),
        new(AtomicService, "AddCohesiveServices", "Register the persistence owner first. For required initial rows see AddPostgresPartition. After building the host, await app.MapServicesAsync<CardApi>()."),
        new(AtomicService, "PointRead", "Guard the same row (card.Entity != null && card.Entity.Active) or use card.Entity?.Active ?? false. RequireValue asserts presence. An absent row cannot be locked. For required rows see snippet AddPostgresPartition and initialForPartition.", "ProcessContext.PointRead"),
        new(AtomicService, "CreatesFrom", "Create the card from a member. The Issue transition returns a bool."),
        new(AtomicService, "Storage.Postgres", "Group participating mappings under one transaction owner. For initial rows per partition see AddPostgresPartition."),
        new(Delivery, "Requires", "State guards drive eligibility. Receipt checks run when applying a reply."),
        new(Delivery, "RequestEffect", "Use Requires for predicates. Omit outstanding unless selecting a direct Boolean intent field. Keep the handles for DeliverFrom.", "outstanding"),
        new(Delivery, "DeliverFrom", "Register the worker as a hosted service in an application. Set RequestTimeout alone to derive the lease.",
            "PostgresDeliveryOptions", "RequestTimeout", "RetryAfter", "MaximumRetryDelay"),
        new(Delivery, "PostgresEntityRepositoryMapping", "Bind the job entity to its existing PostgreSQL table."),
        new(ProviderRequests, "Request", "Declare typed success, terminal rejection and keyed recovery."),
        new(ProviderRequests, "BindIdempotentJson", "Bind submission and lookup to the same contract, including its rejection code."),
        new(ProviderRequests, "ExecuteAsync", "Reuse the key and immutable input on retry."),
        new(ExternalPostgres, "GroupBy", "Group twice and test all members of a left join."),
        new(ExternalPostgres, "ReadTable", "Map externally owned tables with explicit keys and scalar guarantees."),
        new(ExternalPostgres, "ReadAsync", "Bind the query once and pass a typed parameter to the reader.")
    ]);

    internal const string PublicationTemplate =
        "dotnet new cohesive-publication-test --application ../../src/App/App.csproj -o tests/Publication.Tests";


    internal static Example FindExample(string name, string? topic = null) =>
        Examples.SingleOrDefault(e => (topic is null || topic == e.Topic)
            && (e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                || e.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase)))
        ?? throw new ArgumentException($"No matching example. Available (one snippet per group): {ExampleList(topic)}.");

    static readonly Lazy<string> Declaration = new(() => FindExample("Subjects").Code);
    static readonly Lazy<string> Registration = new(() => FindExample("AddCohesiveServices").Code);

    internal static string ServiceExample(string topic) =>
        topic is Delivery or "postgres-transactions"
            ? $"CardApi uses Subjects and BindAtomic for commands and protected reads.\n\n{Registration.Value}\n\n" +
              "MapServicesAsync<CardApi>() maps the routes. See `atomic-service` with `--existing-host`."
            : $"Library example. Each POST has its own transaction. Both GETs require a read grant.\n\n{Declaration.Value}\n\n" +
              "Register with AddCohesiveServices and persistence.ForServices(), then MapServicesAsync<CardApi>(). " +
              "For runnable source, use `cohesive learn atomic-service` or MCP learn(topic=\"atomic-service\", full=true) and run with `--existing-host`.";

    internal static string Excerpt(string source, string region)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var open = $"#region {region}";
        var close = $"#endregion {region}";
        var start = Array.FindIndex(lines, line => line.Trim() == open);
        var end = Array.FindIndex(lines, line => line.Trim() == close);
        if (start < 0 || end <= start + 1 ||
            Array.FindLastIndex(lines, line => line.Trim() == open) != start ||
            Array.FindLastIndex(lines, line => line.Trim() == close) != end)
            throw new InvalidOperationException($"Expected one nonempty {region} region in the example.");
        return "```csharp\n" + string.Join('\n', lines[(start + 1)..end]) + "\n```";
    }

    internal static string Read(string name)
    {
        using var reader = new StreamReader(typeof(SdkCatalog).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing SDK guide resource '{name}'."));
        return reader.ReadToEnd().TrimEnd();
    }

    internal static Capability Get(string topic) => Topics.SingleOrDefault(entry => entry.Topic == topic)
        ?? throw new ArgumentException($"Unknown topic '{topic}'. Available: capabilities, {string.Join(", ", Topics.Select(t => t.Topic))}.");

    internal static string Learn(string topic, string? query = null)
    {
        if (topic == "capabilities") return Index(query);
        if (query is not null) throw new ArgumentException("A search query requires topic=capabilities.");
        return Get(topic).Guide();
    }

    internal static string Index(string? query = null, bool examples = false)
    {
        var entries = Topics.Where(t => !examples || t.Source is not null);
        if (query is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(query);
            if (query.Length > 180) throw new ArgumentException("Search with at most 180 characters.");
            var terms = Words(query);
            entries = entries.Select(entry => (entry, score: Words(entry.Card + " " + entry.Terms).Count(terms.Contains)))
                .Where(hit => hit.score > 0).OrderByDescending(hit => hit.score)
                .ThenBy(hit => hit.entry.Topic, StringComparer.Ordinal).Take(5).Select(hit => hit.entry);
        }
        var cards = string.Join("\n", entries.Select(entry => entry.Card));
        return cards.Length == 0 ? "No topic matched. List capabilities to see all topics." : cards;
    }

    static HashSet<string> Words(string text) => text.ToLowerInvariant().Split([' ', '.', ',', '-', '/', '(', ')', '?', ':'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(word => word.Length > 1 && word is not ("and" or "the" or "to" or "with" or "for" or "an" or "in"))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
