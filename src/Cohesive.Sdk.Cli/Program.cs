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

        var lookup = app.Command("lookup", new Dictionary<string, CliOption>
        {
            ["symbol"] = CliOption.For<string>() with { Required = true },
            ["lockfile"] = CliOption.For(defaultValue: "packages.lock.json", description: "NuGet project lock"),
            ["feed"] = CliOption.For(defaultValue: "packages", description: "Local flat package directory"),
            ["manifest"] = CliOption.For<string>(description: "Optional dependency-manifest.json from the same SDK release"),
            ["offset"] = CliOption.For(defaultValue: 0),
            ["limit"] = CliOption.For(defaultValue: 6)
        }, "Look up an exact public type, member or Type.Member in verified local assemblies");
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
    static string Lookup(CliValues options)
    {
        var inputs = new Dictionary<string, string> { ["packages.lock.json"] = Required(options, "lockfile") };
        if (options.Get<string?>("manifest") is { Length: > 0 } manifest)
            inputs.Add("dependency-manifest.json", manifest);
        foreach (var file in Directory.EnumerateFiles(Required(options, "feed"), "Cohesive*.nupkg"))
            inputs.Add(Path.GetFileName(file), file);
        var result = new SdkLookup().Find("local", inputs.Keys, name => File.ReadAllBytes(inputs[name]),
            Required(options, "symbol"), options.Get<int>("offset"), options.Get<int>("limit"));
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
