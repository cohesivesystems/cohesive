using System.Text.Json;
using Cohesive.Cli;
using Cohesive.Sdk.Discovery;

namespace Cohesive.Sdk.Cli;

internal static class Program
{
    static Task<int> Main(string[] args) => Create().RunAsync(args);

    internal static CliApplication Create(CommandIo? io = null)
    {
        var app = new CliApplication($"Cohesive SDK tools {SdkCatalog.Version}", io)
            .WithoutEnvironmentVariables();
        app.Command("capabilities", new Dictionary<string, CliOption>(), "List SDK topics and packages")
            .OnExecute(context => Print(context.Io, () => SdkCatalog.Index()));
        app.Command("examples", new Dictionary<string, CliOption>(), "List runnable examples. Use learn for instructions")
            .OnExecute(context => Print(context.Io, () => SdkCatalog.Index(examples: true)));
        TextCommand("find", "query", "Search by goal, API or package", query => SdkCatalog.Index(query));
        TextCommand("learn", "topic", "Read a guide including any sample source", topic => SdkCatalog.Learn(topic));
        TextCommand("snippet", "name", "Show a focused SDK example by API name", name => SdkCatalog.FindExample(name).Snippet);
        TextCommand("example", "topic", "Print only the runnable C# source", topic =>
        {
            var example = SdkCatalog.Get(topic).Source ?? throw new ArgumentException("No runnable example. See examples.");
            return SdkCatalog.Read(example);
        });

        if (ApplicationNavigation.Enabled)
        {
            var navigate = app.Command("navigate", new Dictionary<string, CliOption>
            {
                ["query"] = CliOption.For<string>(description: "Substring of route, file, symbol or dependency"),
                ["offset"] = CliOption.For(defaultValue: 0)
            }, "Locate starter routes, handlers, relations, publication bindings and host registration");
            navigate.OnExecute(context => Print(context.Io, () => JsonSerializer.Serialize(
                ApplicationNavigation.Read(context.Configuration.Get<string>("query"),
                    context.Configuration.Get<int>("offset")), JsonSerializerOptions.Web)));
        }

        if (File.Exists(DatabaseInspection.PathName))
        {
            var database = app.Command("database", new Dictionary<string, CliOption>
            {
                ["relation"] = CliOption.For<string>(description: "Qualified or unique short table or view name"),
                ["fixture"] = CliOption.For<string>(description: "Exact fixture name"),
                ["offset"] = CliOption.For(defaultValue: 0),
                ["snapshot"] = CliOption.For<string>(description: "Require this database snapshot digest")
            }, "Inspect exported PostgreSQL schema, triggers, views and fixture rows. Omit options for names");
            database.OnExecute(context => Print(context.Io, () =>
            {
                var options = context.Configuration;
                return JsonSerializer.Serialize(DatabaseInspection.Read(options.Get<string>("relation"),
                    options.Get<string>("fixture"), options.Get<int>("offset"), options.Get<string>("snapshot")),
                    JsonSerializerOptions.Web);
            }));
        }

        if (DatabasePerformance.Enabled)
        {
            app.Command("cloning", new Dictionary<string, CliOption>(), "Inspect PostgreSQL database clone permissions and blockers")
                .OnExecute(context => Print(context.Io, () => JsonSerializer.Serialize(
                    DatabasePerformance.CloningAsync().GetAwaiter().GetResult(), JsonSerializerOptions.Web)));
            var performance = app.Command("performance", new Dictionary<string, CliOption>
            {
                ["relation"] = CliOption.For<string>(description: "Exported table name") with { Required = true },
                ["column"] = CliOption.For<string>(description: "Optional text column for a generic equality plan")
            }, "Read live PostgreSQL scan counters, index usage and an optional planner estimate");
            performance.OnExecute(context => Print(context.Io, () => JsonSerializer.Serialize(
                DatabasePerformance.ReadAsync(context.Configuration.Get<string>("relation")!,
                    context.Configuration.Get<string>("column")).GetAwaiter().GetResult(), JsonSerializerOptions.Web)));
        }

        if (PublicationInspection.Enabled)
        {
            var publication = app.Command("publication", new Dictionary<string, CliOption>
            {
                ["id"] = CliOption.For<string>(description: "Optional publication id"),
                ["source"] = CliOption.For<string>(description: "Physical capture table"),
                ["key"] = CliOption.For<string>(description: "Captured text value (page or foreign key)")
            }, "Inspect live generation, queues and capture sources or explain a source key");
            publication.OnExecute(context => Print(context.Io, () => JsonSerializer.Serialize(
                PublicationInspection.ReadAsync(context.Configuration.Get<string>("id"),
                    context.Configuration.Get<string>("source"), context.Configuration.Get<string>("key")).GetAwaiter().GetResult(),
                JsonSerializerOptions.Web)));
        }

        app.Command("check", new Dictionary<string, CliOption>
        {
            ["project"] = CliOption.For<string>(description: "Trusted, restored app project with CohesiveCheck enabled") with { Required = true }
        }, "Build a project and run its declared preflight checks")
            .OnExecute(async context => await ProjectCheck.RunAsync(
                Required(context.Configuration, "project"), context.Io, context.CancellationToken));

        var explain = app.Command("explain", WorkspaceOptions("id", "Exact exported definition identity", explain: true),
            "Explain an exported definition and its direct consumers without executing the app");
        explain.Argument("id");
        explain.OnExecute(context => Print(context.Io, () =>
        {
            var options = context.Configuration;
            var workspace = InspectionWorkspace.Open(Required(options, "root"), Required(options, "bundle"));
            return JsonSerializer.Serialize(WorkspaceExplanation.Explain(workspace, Required(options, "id"), options.Get<string?>("snapshot"),
                options.Get<int>("offset"), options.Get<int>("bytes")), JsonSerializerOptions.Web);
        }));

        var resolve = app.Command("resolve", WorkspaceOptions("query", "Part of a definition id, name or source"),
            "Find exported identities to use with explain");
        resolve.Argument("query");
        resolve.OnExecute(context => Print(context.Io, () =>
        {
            var options = context.Configuration;
            var workspace = InspectionWorkspace.Open(Required(options, "root"), Required(options, "bundle"));
            var snapshot = options.Get<string?>("snapshot") ?? workspace.Describe(limit: 1).SnapshotId;
            var page = workspace.Resolve(Required(options, "query"), snapshot, options.Get<int>("offset"), 10);
            return JsonSerializer.Serialize(page, JsonSerializerOptions.Web);
        }));

        var trace = app.Command("trace-post", new Dictionary<string, CliOption>
        {
            ["route"] = CliOption.For<string>() with { Required = true },
            ["bundle"] = CliOption.For(defaultValue: "workspace.json", description: "Relative semantic workspace export"),
            ["snapshot"] = CliOption.For<string>(description: "Require this exact snapshot")
        }, "Trace a POST route template to its atomic process graph and HTTP outcomes");
        trace.Argument("route");
        trace.OnExecute(context => Print(context.Io, () =>
        {
            var options = context.Configuration;
            var workspace = new Cohesive.Semantics.SemanticWorkspace(Directory.GetCurrentDirectory(), Required(options, "bundle"));
            return JsonSerializer.Serialize(AtomicPostTrace.Read(workspace, Required(options, "route"),
                options.Get<string>("snapshot")), JsonSerializerOptions.Web);
        }));

        var lookupOptions = new Dictionary<string, CliOption>
        {
            ["symbol"] = CliOption.For<string>() with { Required = true },
            ["lockfile"] = CliOption.For(defaultValue: "packages.lock.json", description: "NuGet project lock"),
            ["feed"] = CliOption.For(defaultValue: "packages", description: "Local flat package directory"),
            ["manifest"] = CliOption.For<string>(description: "Optional dependency-manifest.json from the same SDK release"),
            ["offset"] = CliOption.For(defaultValue: 0),
        };
        var many = app.Command("lookup-many", new Dictionary<string, CliOption>(lookupOptions),
            "Compact signatures for up to eight comma-separated symbols, ten hits each");
        many.Argument("symbol");
        many.OnExecute(context => Print(context.Io, () => Lookup(context.Configuration, many: true)));
        lookupOptions["limit"] = CliOption.For(defaultValue: 6, description: "Matches per page (1–10)");
        lookupOptions["detailed"] = CliOption.For(defaultValue: false, description: "Include documentation and related members");
        var lookup = app.Command("lookup", lookupOptions,
            "Compact signatures for one symbol. Use lookup-many for several");
        lookup.Argument("symbol");
        lookup.OnExecute(context => Print(context.Io, () => Lookup(context.Configuration)));
        return app;

        void TextCommand(string name, string key, string description, Func<string, string> execute)
        {
            var command = app.Command(name, new Dictionary<string, CliOption>
            {
                [key] = CliOption.For<string>() with { Required = true }
            }, description);
            command.Argument(key);
            command.OnExecute(context => Print(context.Io, () => execute(Required(context.Configuration, key))));
        }
    }

    static Dictionary<string, CliOption> WorkspaceOptions(string name, string description, bool explain = false)
    {
        var options = new Dictionary<string, CliOption>
        {
            [name] = CliOption.For<string>(description: description) with { Required = true },
            ["root"] = CliOption.For(defaultValue: ".", description: "Repository root"),
            ["bundle"] = CliOption.For(defaultValue: "artifacts/development.json", description: "Export relative to root"),
            ["snapshot"] = CliOption.For<string>(description: "Pin snapshotId from the first page"),
            ["offset"] = CliOption.For(defaultValue: 0)
        };
        if (explain)
            options["bytes"] = CliOption.For(defaultValue: WorkspaceExplanation.DefaultBytes);
        return options;
    }

    static string Required(CliValues values, string name) => values.Get<string>(name)
        ?? throw new ArgumentException($"Missing {name}.");

    // A CLI invocation has no cached workspace. Only files selected by the
    // operator can be opened, never a path supplied by a package manifest.
    static string Lookup(CliValues options, bool many = false)
    {
        var inputs = new Dictionary<string, string> { ["packages.lock.json"] = Required(options, "lockfile") };
        if (options.Get<string?>("manifest") is { Length: > 0 } manifest)
            inputs.Add("dependency-manifest.json", manifest);
        foreach (var file in Directory.EnumerateFiles(Required(options, "feed"), "Cohesive*.nupkg"))
            inputs.Add(Path.GetFileName(file), file);
        if (many)
        {
            var batch = new SdkLookup().FindMany("local", inputs.Keys, name => File.ReadAllBytes(inputs[name]),
                Required(options, "symbol").Split(',', StringSplitOptions.TrimEntries), options.Get<int>("offset"));
            return JsonSerializer.Serialize(batch, JsonSerializerOptions.Web);
        }
        var result = new SdkLookup().Find("local", inputs.Keys, name => File.ReadAllBytes(inputs[name]),
            Required(options, "symbol"), options.Get<int>("offset"), options.Get<int>("limit"), options.Get<bool>("detailed"));
        return JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }

    static int Print(CommandIo io, Func<string> render)
    {
        try
        {
            io.WriteLine(render());
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException
            or BadImageFormatException or System.Xml.XmlException)
        {
            io.WriteErrorLine(ex.Message);
            return 1;
        }
    }
}
