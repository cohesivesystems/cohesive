using System.Text.Json;
using Cohesive.Transitions.Execution;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class RelationWriteTests
{
    internal sealed record Booking(string Room, int Start, int End, bool Active);
    internal sealed record Room(string Code, bool Enabled);
    internal static readonly Booking Empty = new("", 0, 0, false);
    static readonly DomainModelBuilder Domain = new();
    static readonly DomainEntity<Booking> Bookings = Domain.Entity<Booking>("bookings");
    internal static readonly DomainEntity<Room> Rooms = Domain.Entity<Room>("rooms");

    internal static RelationWritePlan<Booking, Booking, bool> Plan(bool scan = false)
    {
        var exclusive = Bookings.ExcludePeers("exclusive", (a, b) =>
            a.Room == b.Room && a.Active && b.Active && a.Start < b.End && b.Start < a.End);
        if (scan)
            exclusive = Bookings.ExcludePeers("exclusive", (a, b) =>
                a.Active && b.Active && a.Room == b.Room && a.Start < b.End && b.Start < a.End);
        var enabled = Bookings.RequireMatch("enabled", Rooms, (a, b) => a.Room == b.Code && b.Enabled);
        var book = OfflineTransition.Prepare(Bookings.Transition<Booking, bool>(new("book"), new("1"), t => t
            .Requires((_, input) => input.Start < input.End, (_, _) => false)
            .Set(s => s.Room, (_, i) => i.Room)
            .Set(s => s.Start, (_, i) => i.Start)
            .Set(s => s.End, (_, i) => i.End)
            .Set(s => s.Active, (_, _) => true)
            .Return(true)));
        var release = OfflineTransition.Prepare(Bookings.Transition<Booking, bool>(new("release"), new("1"), t => t
            .Set(s => s.Active, (_, _) => false).Return(true)));
        return new RelationWritePlan<Booking, Booking, bool>(Bookings, exclusive)
            .On("book", book, enabled).On("release", release);
    }

    [Fact]
    public void CandidateUsesCurrentFactsAndDoesNotDisplaceAnExistingBookingOnFailure()
    {
        var plan = Plan();
        var writer = plan.Open(Empty);
        var input = new Booking("R", 10, 20, true);
        Assert.Equal("enabled", writer.Execute("book", "a", input, new("missing")).ViolatedInvariant);
        Assert.Empty(writer.Read());
        writer.Put(Rooms, "R", new("R", true));
        Assert.NotNull(writer.Execute("book", "a", input, new("a1")).Accepted);
        Assert.NotNull(writer.Execute("book", "a", input with { Start = 11 }, new("a2")).Accepted);
        Assert.NotNull(writer.Execute("book", "b", input with { Start = 20, End = 30 }, new("b1")).Accepted);
        var snapshot = writer.Snapshot;
        Assert.Equal("exclusive", writer.Execute("book", "b", input, new("conflict")).ViolatedInvariant);
        Assert.Same(snapshot, writer.Snapshot);
        Assert.Null(writer.Execute("book", "c", Empty, new("bad")).Accepted);
        Assert.Same(snapshot, writer.Snapshot);
        writer.Put(Rooms, "R", new("R", false));
        Assert.NotNull(writer.Execute("release", "a", Empty, new("release")).Accepted);
        var restored = plan.Open(Empty, JsonSerializer.Deserialize<RelationWriteSnapshot>(JsonSerializer.Serialize(writer.Snapshot)));
        Assert.Equal("exclusive", restored.Execute("book", "c", input with { Start = 21, End = 25 }, new("restored")).ViolatedInvariant);
        Assert.Equal("enabled", restored.Execute("book", "c", input, new("disabled")).ViolatedInvariant);
        restored.Put(Rooms, "R", new("R", true));
        Assert.NotNull(restored.Execute("book", "c", input, new("c")).Accepted);
        Assert.Equal(3, restored.Read().Count());
        Assert.Throws<ArgumentException>(() => writer.Put(Bookings, "b", input));
    }

    [Fact]
    public void RulesDetermineReadSetsAndFollowChangesOfOwner()
    {
        var writer = Plan().Open(Empty);
        Assert.Equal(["exclusive", "enabled"], writer.InvariantsFor("book").Select(rule => rule.Name));
        Assert.Equal("Room", writer.InvariantsFor("book")[0].Correlation.Equality?.Related);
        Assert.Equal(Rooms.Definition.Shape.Id.Value, writer.InvariantsFor("book")[1].SourceId);
        Assert.False(Assert.Single(writer.InvariantsFor("release")).RequireMatch);
        writer.Put(Rooms, "1", new("R", true));
        writer.Put(Rooms, "2", new("S", true));
        var original = new Booking("R", 10, 20, true);
        var moved = original with { Room = "S" };
        Assert.NotNull(writer.Execute("book", "a", original, new("a1")).Accepted);
        Assert.NotNull(writer.Execute("book", "a", moved, new("a2")).Accepted);
        Assert.NotNull(writer.Execute("book", "b", original, new("b")).Accepted);
        Assert.Equal("exclusive", writer.Execute("book", "c", moved, new("c")).ViolatedInvariant);
    }

    [Fact]
    public void LookupPreservesOperandOrderAndNeverPrunesAnAlternative()
    {
        var reversed = Bookings.RequireMatch("enabled", Rooms, (a, b) => b.Code == a.Room && b.Enabled);
        Assert.Equal("Room", reversed.Correlation.Equality?.Proposed);
        Assert.Equal("Code", reversed.Correlation.Equality?.Related);
        var alternative = Bookings.ExcludePeers("alternative", (a, b) => a.Room == b.Room || a.Start == b.Start);
        Assert.Null(alternative.Correlation.Equality);
        var book = OfflineTransition.Prepare(Bookings.Transition<Booking, bool>(new("alternative"), new("1"), t => t
            .Set(s => s.Room, (_, i) => i.Room)
            .Set(s => s.Start, (_, i) => i.Start)
            .Return(true)));
        var writer = new RelationWritePlan<Booking, Booking, bool>(Bookings, alternative).On("book", book).Open(Empty);
        Assert.NotNull(writer.Execute("book", "a", new("R", 10, 20, true), new("a")).Accepted);
        Assert.Equal("alternative", writer.Execute("book", "b", new("S", 10, 20, true), new("b")).ViolatedInvariant);
    }

    [Fact]
    public void NumericEqualityChecksAllPeersAndNullDoesNotSelectAStringBucket()
    {
        var reserve = OfflineTransition.Prepare(Bookings.Transition<Booking, bool>(new("reserve"), new("1"), t => t
            .Set(s => s.Start, (_, i) => i.Start)
            .Return(true)));
        var writer = new RelationWritePlan<Booking, Booking, bool>(Bookings,
            Bookings.ExcludePeers("start", (a, b) => a.Start == b.Start))
            .On("reserve", reserve).Open(Empty);
        Assert.NotNull(Assert.Single(writer.InvariantsFor("reserve")).Correlation.Equality);
        var input = new Booking("R", 1, 2, true);
        Assert.NotNull(writer.Execute("reserve", "a", input, new("a")).Accepted);
        Assert.Equal("start", writer.Execute("reserve", "b", input, new("b")).ViolatedInvariant);

        // Nullable string equality is rejected by the authoring layer. Exercise the observation boundary.
        var row = JsonSerializer.Deserialize<Cohesive.Model.ObservationValue>("""{"Room":null}""");
        Assert.Null(Cohesive.Relations.Authoring.RelationEquality.Key(row, "Room"));
    }

    [Fact]
    public async Task SimultaneousClaimsAdmitExactlyOneWriter()
    {
        var writer = Plan().Open(Empty);
        writer.Put(Rooms, "R", new("R", true));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 16).Select(async i =>
        {
            await start.Task;
            return writer.Execute("book", $"booking-{i}", new Booking("R", 10, 20, true), new($"claim-{i}"));
        }).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(tasks);
        Assert.Single(outcomes, r => r.Accepted is not null);
        Assert.Equal(15, outcomes.Count(r => r.ViolatedInvariant == "exclusive"));
        Assert.Single(writer.Read());
    }
}
