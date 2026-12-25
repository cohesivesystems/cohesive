using System.Text.Json;
using System.Text.Json.Nodes;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Sdk.Discovery;
using Npgsql;

namespace Cohesive.Semantics.Tests;

public sealed class RootedInspectionTests : IDisposable
{
    public sealed record Account(string Id);
    public sealed record Line(string Id, string AccountId, string RateCode, int Rank);
    public sealed record Rate(string Id, string Name);
    public sealed record Item(string Id, int Rank, string? Name);
    public sealed record Summary(string Id, IReadOnlyList<Item> Lines);

    readonly string root = Directory.CreateTempSubdirectory().FullName;

    static JsonElement[] Documents(bool source = false, bool ordered = false, int? cache = null)
    {
        var plan = RelationQuery.Expression().Rooted<Account>(a => a.Id);
        var lines = plan.Children<Line>(l => l.AccountId);
        var rates = plan.Optional<Line, Rate>(lines, l => l.RateCode);
        var relation = plan.Project<Summary>().Identity(s => s.Id)
            .Collection(s => s.Lines, lines, l => l.Id, i => i.Id, items =>
            {
                items.Field(i => i.Rank, lines, l => l.Rank).Field(i => i.Name, rates, r => r.Name);
                if (ordered) items.OrderBy(i => i.Rank);
            }).BuildRelation(new("Summary"));
        using var sql = new NpgsqlConnection();
        var tables = PostgresRootedView.For<Account>(sql, "accounts", a => a.Id, new(2, 16, 32))
            .Table<Line>("lines", l => l.AccountId)
            .Table<Rate>("rates", r => r.Id);
        if (cache is int capacity) tables.ChangesFrom(RootedChangeSource.Ordered(capacity));
        if (source) tables.UseSourceLookup<Rate>();
        return tables.Open("billing", relation, s => s.Id).ExportInspection();
    }

    ExplanationPage Explain(JsonElement[] documents, string id = "Summary")
    {
        File.WriteAllText(Path.Combine(root, "app.cs"), "// fixture");
        SemanticWorkspaceExport.WriteDocuments(root, "bundle.json", ["app.cs"], "test", _ => documents);
        return WorkspaceExplanation.Explain(InspectionWorkspace.Open(root, "bundle.json"), id, null);
    }

    [Fact]
    public void ReportsSourceOrderAndCacheCapacity()
    {
        var page = Explain(Documents(cache: 128));
        Assert.Contains(page.Facts, f => f.Contains("ApplyAsync requires source order") && f.Contains("128 roots"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReportsBoundRoutesAndPerCallGuarantees(bool source)
    {
        var docs = Documents(source);
        var page = Explain(docs);
        Assert.Contains("Line.AccountId owner Account (index)", page.Facts);
        Assert.Contains($"Rate.Id via Line.RateCode ({(source ? "current source" : "index")})", page.Facts);
        Assert.Contains(page.Facts, f => f.Contains("old and new owners"));
        Assert.Contains(page.Facts, f => f.Contains("missing targets"));
        Assert.Equal(source, page.Facts.Any(f => f.Contains("Delayed moves")));
        Assert.Contains(page.Facts, f => f.Contains("Separate calls commit independently"));
        Assert.Contains("ApplyAsync: adapter owns ReadCommitted transaction", page.Facts);
        Assert.Contains("ApplyOrderedAsync: adapter owns ReadCommitted transaction", page.Facts);
        Assert.Contains(page.Facts, f => f.Contains("source-ordered changes"));
        Assert.Contains("ApplyInTransactionAsync: caller owns ReadCommitted transaction", page.Facts);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(page, JsonSerializerOptions.Web).Length < 2048);
        Assert.DoesNotContain(page.Facts, f => f.Contains("relationship:v1:sha256"));
        Assert.Contains("uses Summary (exact)", Explain(docs, "view:billing").Facts);
    }

    [Fact]
    public void BareOrMismatchedRelationsCannotBorrowPublicationGuarantees()
    {
        var docs = Documents();
        var changed = Documents(ordered: true);
        var mixed = new[] { changed[0], docs[1] };
        foreach (var page in new[] { Explain([docs[0]]), Explain(mixed), Explain(mixed, "view:billing") })
            Assert.DoesNotContain(page.Facts, f => f.Contains("ReadCommitted"));
        Assert.Contains("consumer view:billing (mismatch)", Explain(mixed).Facts);
        Assert.Contains(Explain(mixed, "view:billing").Facts, f => f.Contains("withheld"));
    }

    [Fact]
    public void RejectsAlteredMaintenanceEvidence()
    {
        var docs = Documents();
        var json = JsonNode.Parse(docs[1].GetRawText())!;
        json["payload"]!["root"] = "Different";
        docs[1] = JsonSerializer.SerializeToElement(json);
        Assert.ThrowsAny<JsonException>(() => Explain(docs));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
