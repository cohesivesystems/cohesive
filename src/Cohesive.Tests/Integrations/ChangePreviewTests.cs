using System.Text.Json.Serialization;
using Cohesive.Integrations.Authoring;
using Cohesive.Transitions.Execution;

namespace Cohesive.Tests.Integrations;

public sealed class ChangePreviewTests
{
    public record Meter(string Id, [property: JsonPropertyName("units")] int Reading, string Owner);
    public record Edit(int Delta, string Owner);
    public record ReadingChanged(string Owner, int Start, int End);

    readonly DomainEntity<Meter> meters = new DomainModelBuilder().Entity<Meter>("meters");
    readonly Meter before = new("m", 4, "original");
    readonly OfflineTransition<Meter, Edit, bool> adjust;

    public ChangePreviewTests()
    {
        adjust = OfflineTransition.Prepare(meters.Transition<Edit, bool>(new("adjust"), new("1"), t => t
            .Requires((_, edit) => edit.Delta >= 0, (_, _) => false)
            .Set(m => m.Reading, (m, edit) => m.Reading + edit.Delta)
            .Set(m => m.Owner, (_, edit) => edit.Owner)
            .Return(true)));
    }

    [Fact]
    public void UsesFinalStateAndPreservesNonEmittingDecision()
    {
        var preview = adjust.WhenChanged(m => m.Reading, meters.Event<ReadingChanged>(),
            (start, end) => new ReadingChanged(start.Owner, start.Reading, end.Reading));
        var (result, proposal) = preview.Execute(before, new(3, "other"), new("test"));
        Assert.NotNull(proposal);
        Assert.Equal(new ReadingChanged("original", 4, 7), proposal.Fact);
        Assert.Equal(new Meter("m", 7, "other"), result.State);
        Assert.Equal(adjust.Reference, result.Decision.Evidence.Definition);
        Assert.Empty(result.Decision.Emissions);
        var watch = preview.Subscribe("watch").WhereEquals(x => x.Owner, "original");
        Assert.True(watch.WhereEquals(x => x.End, 7).MatchesPreview(proposal));
        Assert.False(watch.WhereEquals(x => x.Start, 7).MatchesPreview(proposal));
        var next = adjust.WhenChanged(m => m.Reading, meters.Event<ReadingChanged>(preview.Event.Id, new("2")),
            (start, end) => new ReadingChanged(start.Owner, start.Reading, end.Reading));
        Assert.False(next.Subscribe("next").MatchesPreview(proposal));
    }

    [Theory]
    [InlineData(-1, "other", false)]
    [InlineData(0, "other", true)]
    [InlineData(0, "original", true)]
    public void RejectionAndUnrelatedWritesProposeNothing(int delta, string owner, bool accepted)
    {
        var preview = adjust.WhenChanged(m => m.Reading, meters.Event<ReadingChanged>(),
            (start, end) => new ReadingChanged(start.Owner, start.Reading, end.Reading));
        var (result, proposal) = preview.Execute(before, new(delta, owner), new("test"));
        Assert.Equal(accepted, result.IsAccepted);
        Assert.Equal(accepted ? owner : before.Owner, result.State.Owner);
        Assert.Null(proposal);
        Assert.False(preview.Subscribe("watch").MatchesPreview(proposal));
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(4, false)]
    public void ComparesTheNormalizedCandidateInsteadOfRawInput(int cap, bool changed)
    {
        var limit = meters.Transition<Edit, bool>(new("limit"), new("1"), t => t
            .Set(m => m.Reading, (_, e) => e.Delta > 7 ? 7 : 4)
            .Return(true));
        var preview = OfflineTransition.Prepare(limit).WhenChanged(m => m.Reading, meters.Event<ReadingChanged>(),
            (start, end) => new ReadingChanged(start.Owner, start.Reading, end.Reading));
        var (result, proposal) = preview.Execute(before, new(cap + 1, "new"), new("test"));
        Assert.Equal(cap, result.State.Reading);
        Assert.Equal(changed, proposal is not null);
        if (changed) Assert.True(preview.Subscribe("watch").WhereEquals(e => e.End, cap).MatchesPreview(proposal));
    }

    [Fact]
    public void AnExistingProducerSubscriptionCanMatchTheSameFact()
    {
        var fact = meters.Event<ReadingChanged>();
        var producer = meters.Command<Edit, bool>(t => t
            .Emit(fact.Contract, (m, e) => new ReadingChanged(m.Owner, m.Reading, e.Delta))
            .Return(true));
        var preview = adjust.WhenChanged(m => m.Reading, fact,
            (a, b) => new ReadingChanged(a.Owner, a.Reading, b.Reading));
        var (_, proposal) = preview.Execute(before, new(3, "other"), new("preview"));
        var emitted = OfflineTransition.Prepare(producer.Transition).Execute(before, new(7, "other"), new("emit"));
        var subscription = producer.Subscribe("watch", fact).WhereEquals(x => x.End, 7);
        Assert.True(subscription.Matches(Assert.Single(emitted.Decision.Emissions)));
        Assert.True(subscription.MatchesPreview(proposal));
        Assert.Equal(subscription.FilterFingerprint, preview.Subscribe("watch").WhereEquals(x => x.End, 7).FilterFingerprint);
    }

    [Fact]
    public void RejectsWrongOwnerAndNonFieldSelectorsDuringSetup()
    {
        var other = new DomainModelBuilder().Entity<Meter>("other").Event<ReadingChanged>();
        Assert.Throws<ArgumentException>(() => adjust.WhenChanged(m => m.Reading, other,
            (a, b) => new ReadingChanged(a.Owner, a.Reading, b.Reading)));
        Assert.Throws<ArgumentException>(() => adjust.WhenChanged(m => 1, meters.Event<ReadingChanged>(),
            (a, b) => new ReadingChanged(a.Owner, a.Reading, b.Reading)));
    }
}
