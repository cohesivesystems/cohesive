using System.Text.Json;
using Cohesive.Sdk.Discovery;

namespace Cohesive.Semantics.Tests;

public sealed class DatabaseInspectionTests
{
    static byte[] Export(int size = 1) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        version = 1,
        source = "sample",
        relations = Enumerable.Range(0, 25).ToDictionary(i => $"public.t{i:00}", i => new { columns = new[] { "id int" } }),
        fixtures = new { demo = new[] { new { value = new string('a', size) } } }
    });

    [Fact]
    public void PagesInventoryAndRequiresExactNamesAndDigest()
    {
        var bytes = Export();
        var first = DatabaseInspection.Inspect(bytes);
        Assert.Equal("demo", Assert.Single(first.Fixtures));
        Assert.Equal(23, first.Relations.Length);
        var last = DatabaseInspection.Inspect(bytes, offset: first.NextOffset!.Value, expectedSnapshot: first.SnapshotId);
        Assert.Equal(new[] { "public.t23", "public.t24" }, last.Relations);
        Assert.Null(last.NextOffset);
        Assert.Empty(last.Fixtures);
        Assert.Equal("a", DatabaseInspection.Inspect(bytes, fixture: "demo").Detail!.Value[0].GetProperty("value").GetString());
        Assert.Equal("id int", DatabaseInspection.Inspect(bytes, "public.t00").Detail!.Value.GetProperty("columns")[0].GetString());
        Assert.Throws<InvalidOperationException>(() => DatabaseInspection.Inspect(Export(2), expectedSnapshot: first.SnapshotId));
    }

    [Fact]
    public void ShortRelationsResolveOnlyWhenUnique()
    {
        var bytes = Export();
        Assert.Equal("public.t00", DatabaseInspection.Inspect(bytes, "t00").Selected);
        var ambiguous = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, source = "sample", fixtures = new { },
            relations = new Dictionary<string, object> { ["a.stock"] = new { }, ["b.stock"] = new { } }
        });
        var error = Assert.Throws<ArgumentException>(() => DatabaseInspection.Inspect(ambiguous, "stock"));
        Assert.Contains("a.stock, b.stock", error.Message);
        Assert.Equal("b.stock", DatabaseInspection.Inspect(ambiguous, "b.stock").Selected);
        Assert.Throws<ArgumentException>(() => DatabaseInspection.Inspect(ambiguous, "c.stock"));
    }

    [Fact]
    public void RejectsUnknownKeysOversizedSamplesAndInvalidRequests()
    {
        var bytes = Export(17000);
        Assert.Throws<InvalidDataException>(() => DatabaseInspection.Inspect(bytes, fixture: "demo"));
        Assert.Throws<ArgumentException>(() => DatabaseInspection.Inspect(bytes, "../demo"));
        Assert.Throws<ArgumentException>(() => DatabaseInspection.Inspect(bytes, "public.t00", "demo"));
        Assert.Throws<ArgumentException>(() => DatabaseInspection.Inspect(bytes, offset: -1));
        Assert.Throws<InvalidDataException>(() => DatabaseInspection.Inspect("{}"u8.ToArray()));
    }
}
