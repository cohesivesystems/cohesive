using Cohesive.Sdk.Discovery;

namespace Cohesive.Semantics.Tests;

public sealed class ApplicationNavigationTests
{
    [Fact]
    public void FollowsLocalRouteParameterAndHandlerAcrossNamedAndPositionalArguments()
    {
        var source = new Dictionary<string, string> { ["Web.cs"] = """
            class Host {
                void Register() {
                    Map("/a");
                    Map(path: "/b");
                    void Map(string path) {
                        app.MapPut(path, () => Handle());
                        void Handle() { }
                    }
                }
                void Other() { Map("/unrelated"); void Map(string path) {} }
            }
            """ };
        var page = ApplicationNavigation.Inspect(source, "put");
        Assert.Equal(new[] { "PUT /a", "PUT /b" }, page.Items.Select(r => r.Symbol));
        Assert.All(page.Items, item => Assert.Contains("Handle@Web.cs:7", item.Dependencies));
        source["Web.cs"] = source["Web.cs"].Replace("/a", "/new");
        Assert.NotEqual(page.Snapshot, ApplicationNavigation.Inspect(source).Snapshot);
        Assert.Empty(ApplicationNavigation.Inspect(source, "/unrelated").Items);
    }

    [Fact]
    public void ShowsPublicationAndRelationDependenciesAcrossFilesWithoutBuilding()
    {
        var source = new Dictionary<string, string> {
            ["Read.cs"] = "partial class View { RelationQuery<int, Row> Active { get; } = Build(); }",
            ["Host.cs"] = """
                partial class View {
                    void Bind() {
                        Materialization.DefinePerInput(new("active/items"), Active).WatchMappedThrough<Child, Parent>();
                        services.AddHostedService(p => p.GetRequiredService<View>());
                    }
                }
                """
        };
        var page = ApplicationNavigation.Inspect(source, "Active");
        Assert.Contains(page.Items, x => x.Kind == "relation" && x.At == "Read.cs:1");
        Assert.Contains(page.Items, x => x.Symbol == "active/items" && x.Dependencies.Contains("Active@Read.cs:1"));
        Assert.Equal("binding", Assert.Single(ApplicationNavigation.Inspect(source, "Child").Items).Kind);
        Assert.Equal("host", Assert.Single(ApplicationNavigation.Inspect(source, "Hosted").Items).Kind);
    }

    [Fact]
    public void PagesWithoutExecutingOrProjectingBodies()
    {
        var source = new Dictionary<string, string> {
            ["Program.cs"] = string.Join("\n", Enumerable.Range(0, 25).Select(i => $"app.MapGet(\"/{i}\", () => Secret());"))
        };
        var page = ApplicationNavigation.Inspect(source);
        Assert.Equal(24, page.NextOffset);
        Assert.Single(ApplicationNavigation.Inspect(source, offset: 24).Items);
        Assert.Throws<ArgumentException>(() => ApplicationNavigation.Inspect(source, offset: -1));
        Assert.Throws<ArgumentException>(() => ApplicationNavigation.Inspect(source, new string('x', 121)));
        source["Program.cs"] = "class {";
        Assert.Throws<InvalidDataException>(() => ApplicationNavigation.Inspect(source));
    }
}
