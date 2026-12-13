using System.Collections.Immutable;
using System.Text.Json;
using Cohesive.Relations.Migrations;
using Cohesive.Storage.Materialization;

namespace Cohesive.Tests.Storage;

public sealed class MigrationRunTests
{
    static readonly MigrationRun Run = new("mapping", "plan", "cut", new("generation"));
    readonly List<string> writes = [];
    readonly List<MigrationCheckpoint> saved = [];

    static MigrationReference Page(params string[] keys) =>
        new(keys.ToImmutableDictionary(key => key, key => ObservationValue.FromString(key)), []);

    static async IAsyncEnumerable<MigrationReference> Pages(params MigrationReference[] pages)
    {
        await Task.Yield();
        foreach (var page in pages) yield return page;
    }

    Task Write(string key, ObservationValue value, CancellationToken token)
    {
        writes.Add(key);
        return Task.CompletedTask;
    }

    Task Save(MigrationCheckpoint position, CancellationToken token)
    {
        saved.Add(position);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(" ", "plan", "cut")]
    [InlineData("mapping", "", "cut")]
    [InlineData("mapping", "plan", "\t")]
    public void Invalid_affinity_cannot_reach_verification(string mapping, string plan, string cut) =>
        Assert.ThrowsAny<ArgumentException>(() => new MigrationRun(mapping, plan, cut, Run.Generation));

    [Fact]
    public void Default_generation_is_invalid() =>
        Assert.ThrowsAny<ArgumentException>(() => new MigrationRun("mapping", "plan", "cut", default));

    [Fact]
    public async Task Over_budget_source_fails_before_any_write_or_checkpoint()
    {
        var pages = Enumerable.Range(1, Run.Limits.MaximumRoots + 1)
            .Chunk(Run.Limits.MaximumPageSize).Select(chunk => Page([.. chunk.Select(i => $"key-{i}")]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run.TransferAsync(Pages([.. pages]), Write, Save));
        Assert.Empty(writes);
        Assert.Empty(saved);
    }

    [Fact]
    public async Task One_root_pages_can_fill_the_default_scope()
    {
        var pages = Enumerable.Range(1, Run.Limits.MaximumRoots).Select(i => Page($"key-{i}"));
        var final = await Run.TransferAsync(Pages([.. pages]), Write, Save);
        Assert.Equal(Run.Limits.MaximumRoots, final.Roots);
        Assert.Equal(final.Roots, final.Pages);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task Explicit_page_size_and_count_bounds_are_checked_before_writing(int size, int count)
    {
        var run = new MigrationRun("mapping", "plan", "cut", Run.Generation, new(maximumPageSize: size, maximumPages: count));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.TransferAsync(Pages(Page("a"), Page("b", "c")), Write, Save));
        Assert.Empty(writes);
        Assert.Empty(saved);
    }

    [Fact]
    public async Task A_duplicate_on_the_last_page_invalidates_the_entire_scope()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run.TransferAsync(Pages(Page("a"), Page("a")), Write, Save));
        Assert.Empty(writes);
        Assert.Empty(saved);
    }

    [Fact]
    public async Task Acknowledged_write_without_checkpoint_replays_only_the_unfinished_page()
    {
        var source = new[] { Page("a"), Page("b") };
        await Assert.ThrowsAsync<IOException>(() => Run.TransferAsync(Pages(source), Write,
            (position, token) => position.Pages == 2 ? throw new IOException("Checkpoint unavailable") : Save(position, token)));
        var checkpoint = JsonSerializer.Deserialize<MigrationCheckpoint>(JsonSerializer.Serialize(Assert.Single(saved)))!;
        Assert.Equal(Run, checkpoint.Run);
        Assert.Throws<InvalidOperationException>(() => Run.Verify(checkpoint, source[0], source[0].Rows));

        var final = await Run.TransferAsync(Pages(source), Write, Save, checkpoint);
        Assert.Equal(["a", "b", "b"], writes);
        var expected = Page("a", "b");
        Assert.Equal(2, Run.Verify(final, expected, expected.Rows).Roots);
        Assert.Equal(final, await Run.TransferAsync(Pages(source), Write, Save, final));
        Assert.Equal(2, saved.Count);
    }

    [Fact]
    public async Task Resume_rejects_changed_prefix_tail_or_page_order_even_at_identical_counts()
    {
        var first = Page("a");
        var last = Page("b");
        await Run.TransferAsync(Pages(first, last), Write, Save);
        var checkpoint = saved[0];
        writes.Clear();
        saved.Clear();
        static MigrationReference Changed(MigrationReference page, string key) =>
            page with { Rows = page.Rows.SetItem(key, ObservationValue.FromString("changed")) };

        foreach (var source in new[] { Pages(last, first), Pages(Changed(first, "a"), last),
            Pages(first, Changed(last, "b")), Pages(first, Page("c")), Pages(first), Pages(Page("a", "b")) })
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run.TransferAsync(source, Write, Save, checkpoint));
        Assert.Empty(writes);
        Assert.Empty(saved);
    }

    [Fact]
    public async Task Tampered_position_cannot_skip_a_page()
    {
        var source = new[] { Page("a"), Page("b") };
        await Run.TransferAsync(Pages(source), Write, Save);
        var trusted = saved[0];
        writes.Clear();
        saved.Clear();
        foreach (var checkpoint in new[] { trusted with { Roots = 2 }, trusted with { Pages = 3 },
            trusted with { SourceDigest = "" }, trusted with { TotalPages = 1 } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run.TransferAsync(Pages(source), Write, Save, checkpoint));
        Assert.Empty(writes);
        Assert.Empty(saved);
    }
}
