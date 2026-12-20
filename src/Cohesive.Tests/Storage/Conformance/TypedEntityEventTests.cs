using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Storage;
using Cohesive.Transitions.Execution;

namespace Cohesive.Tests.Storage.Conformance;

public sealed class TypedEntityEventTests
{
    public sealed record Account(decimal Balance);
    public sealed record Payment(decimal Amount, decimal ExchangeRate, string Currency, string Secret);
    public sealed record PaymentApplied(decimal Amount, decimal ExchangeRate, string Currency);
    public sealed record Incomplete(decimal Amount);
    public sealed record Extra(decimal Amount, decimal ExchangeRate, string Reference);
    public sealed record Wrong(decimal Amount, string ExchangeRate);
    public sealed record Renamed([property: JsonPropertyName("debit")] decimal OriginalAmount, decimal ExchangeRate, string Currency);
    public sealed record Aliased([property: JsonPropertyName("Amount")] decimal Debit, decimal ExchangeRate);
    static readonly DomainEntity<Account> Accounts = new DomainModelBuilder().Entity<Account>("accounts");

    static Transition<Account, Payment, bool> Pay<TFact>(EntityEvent<Account, TFact> fact,
        Action<EventMapping<Payment, TFact>>? map = null) where TFact : notnull =>
        Accounts.Transition<Payment, bool>(new("pay"), new("1"), t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
            .Emit(fact, map).Return(true));

    static void CheckReplay(Transition<Account, Payment, bool> producer, object expectedPayload)
    {
        var policy = EntityRuntime.For(Accounts).EventSourced().Record(producer).Events!;
        var prior = Accounts.Definition.CreateState("a", ObservationValue.FromObject(new Account(300)).Fields!).Snapshot;
        var opening = policy.Apply(null, policy.Prepare(null, new(prior)));
        var plan = producer.Compile().Plan!;
        var input = ObservationValue.FromObject(new Payment(100, 1.15m, "EUR", "private"));
        var decision = TransitionReferenceInterpreter.DecideFullState(plan, new("pay"),
            PortableValue.Concrete(plan.Definition.Input, input),
            PortableValue.Concrete(plan.Definition.Observation, prior.Observation.Value));
        var after = TransitionStateProjector.ApplyToEntity(Accounts.Definition, "a", decision, prior).Snapshot;
        Assert.Equal(ObservationValue.FromObject(new Account(185)), after.Observation.Value);
        var entry = policy.Prepare(opening, new(after) { Decision = decision });
        Assert.Equal(ObservationValue.FromObject(expectedPayload), entry.Fact!.Value);
        Assert.Equal(after, policy.Apply(opening, entry).State);
    }

    [Fact]
    public void ContractPrecedesProducerAndOnlyDeclaredFieldsAreRetained()
    {
        var fact = Accounts.Event<PaymentApplied>();
        Assert.Equal("shape.entity.accounts/events/payment-applied", fact.Id.Value);
        Assert.Equal("1", fact.Revision.Value);
        var command = Accounts.Command<Payment, bool>(t => t
            .Set(s => s.Balance, (s, c) => s.Balance - c.Amount * c.ExchangeRate)
            .Emit(fact).Return(true));
        Assert.Equal(fact.Contract.Document.Reference, Assert.Single(command.Events).Reference);
        CheckReplay(command.Transition, new PaymentApplied(100, 1.15m, "EUR"));
        CheckReplay(Pay(Accounts.Event<Aliased>()), new { Amount = 100, ExchangeRate = 1.15m });
    }

    [Fact]
    public void DirectMappingRewritesLocalsAndPreservesContext()
    {
        var fact = Accounts.Event<Renamed>(new("payments"), new("2"));
        var command = Accounts.Transition<Payment, bool>(new("debit"), new("1"), t =>
        {
            var balance = t.Let(new("calculate"), new("available"), (s, c) => s.Balance - c.Amount * c.ExchangeRate);
            t.Set(new("write"), s => s.Balance, balance)
                .Emit(fact, e => e.Map(f => f.OriginalAmount, c => c.Amount)).Return(true);
        });
        CheckReplay(command, new { debit = 100, ExchangeRate = 1.15m, Currency = "EUR" });
        var runtime = EntityRuntime.For(Accounts).EventSourced().Record(command);
        Assert.Equal(command.DerivedEvent!.Evolution.Reference, runtime.EventsOf(fact).Definition.Evolution);
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(Accounts.Event<Renamed>(new("payments"), new("1"))));
        Assert.Throws<ArgumentException>(() => runtime.EventsOf(Accounts.Event<Incomplete>(new("payments"), new("2"))));
        Assert.Throws<ArgumentException>(() => EntityRuntime.For(Accounts).EventSourced().EventsOf(fact));
    }

    [Fact]
    public void PopulationAndReplayFailuresIdentifyTheMissingOrIncompatibleMember()
    {
        var missing = Assert.Throws<EventMappingException>(() => Pay(Accounts.Event<Extra>()));
        Assert.Equal(EventMappingException.Population, missing.Code);
        Assert.Equal("Reference", missing.Field);
        var mismatch = Assert.Throws<EventMappingException>(() => Pay(Accounts.Event<Wrong>()));
        Assert.Equal(EventMappingException.Population, mismatch.Code);
        Assert.Equal("ExchangeRate", mismatch.Field);
        var incomplete = Accounts.Event<Incomplete>();
        var replay = Assert.Throws<EventMappingException>(() => Pay(incomplete));
        Assert.Equal(EventMappingException.Replay, replay.Code);
        Assert.Equal(incomplete.Id, replay.EventId);
        Assert.Equal("ExchangeRate", replay.Field);
        Assert.Contains("Balance", replay.Message);
    }

    [Fact]
    public void ExplicitMappingsOverrideSameNameMatchesSimultaneously()
    {
        var fact = Accounts.Event<PaymentApplied>();
        var command = Pay(fact, e => e
            .Map(f => f.Amount, c => c.ExchangeRate)
            .Map(f => f.ExchangeRate, c => c.Amount));
        CheckReplay(command, new PaymentApplied(1.15m, 100, "EUR"));
        var runtime = EntityRuntime.For(Accounts).EventSourced().Record(command);
        Assert.Throws<ArgumentException>(() => runtime.Record(Pay(fact)));
    }

    [Fact]
    public void RejectsComputedAndDuplicateOverrides()
    {
        var fact = Accounts.Event<Renamed>();
        Assert.Throws<ArgumentException>(() => Pay(fact, e => e.Map(x => x.OriginalAmount, c => c.Amount * 2)));
        Assert.Throws<ArgumentException>(() => Pay(fact, e => e
            .Map(x => x.OriginalAmount, c => c.Amount).Map(x => x.OriginalAmount, c => c.ExchangeRate)));
    }
}
