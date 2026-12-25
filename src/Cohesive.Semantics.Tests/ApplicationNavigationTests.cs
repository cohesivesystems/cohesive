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
    public void PagesWithoutExecutingSource()
    {
        var source = new Dictionary<string, string> {
            ["Program.cs"] = string.Join("\n", Enumerable.Range(0, 25).Select(i => $"app.MapGet(\"/{i}\", () => Secret());"))
        };
        var page = ApplicationNavigation.Inspect(source);
        Assert.Equal(24, page.NextOffset);
        var ranked = ApplicationNavigation.Inspect(source, "get missing");
        Assert.Equal(6, ranked.NextOffset);
        Assert.Equal("GET /6", ApplicationNavigation.Inspect(source, "get missing", 6).Items.First().Symbol);
        Assert.Single(ApplicationNavigation.Inspect(source, offset: 24).Items);
        Assert.Throws<ArgumentException>(() => ApplicationNavigation.Inspect(source, offset: -1));
        Assert.Throws<ArgumentException>(() => ApplicationNavigation.Inspect(source, new string('x', 121)));
        source["Program.cs"] = "class {";
        Assert.Throws<InvalidDataException>(() => ApplicationNavigation.Inspect(source));
    }

    [Fact]
    public void RanksDistinctTermsAndKeepsLiteralRoutes()
    {
        var files = new Dictionary<string, string> { ["Routes.cs"] = """
            app.MapPut("/stock", Write);
            app.MapPut("/stock/line", Write);
            app.MapGet("/catalog", Read);
            """ };
        var page = ApplicationNavigation.Inspect(files, "line PUT stock unknown stock");
        Assert.Equal(new[] { "PUT /stock/line", "PUT /stock" }, page.Items.Select(x => x.Symbol));
        Assert.Equal("PUT /stock", ApplicationNavigation.Inspect(files, "PUT /stock").Items.First().Symbol);
        Assert.Empty(ApplicationNavigation.Inspect(files, "PUT /absent").Items);
        Assert.Empty(ApplicationNavigation.Inspect(files, "orbit nebula").Items);
        Assert.Equal(page.Items.Last().Symbol, ApplicationNavigation.Inspect(files, "line PUT stock", 1).Items.Single().Symbol);
    }

    [Fact]
    public void ReturnsCompactDeclarationLinesOnIdentifierMisses()
    {
        var files = new Dictionary<string, string> { ["Site.cs"] = """
            class Site {
                Index<Row> Data { get; }
                void MapSite() {
                    Secret();
                }
            }
            """ };
        Assert.Equal("void MapSite() {", ApplicationNavigation.Inspect(files, "MapSite").Items.Single().Excerpt);
        Assert.Equal("Data", ApplicationNavigation.Inspect(files, "Index").Items.Single().Symbol);
        files["Long.cs"] = "app.MapGet(\"/a\", Read); //" + new string('x', 300);
        Assert.Equal(160, ApplicationNavigation.Inspect(files, "/a").Items.Single().Excerpt.Length);
    }
}
