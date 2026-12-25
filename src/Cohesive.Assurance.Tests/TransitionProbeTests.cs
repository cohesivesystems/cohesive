using Cohesive.Transitions.Execution;
using Cohesive.Model.Authoring;
using Cohesive.Machines;
using Cohesive.Transitions.Machines;
using Cohesive.Transitions.Assurance;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.IR;

namespace Cohesive.Assurance.Tests;

public sealed class TransitionProbeTests
{
    public sealed record Stock(string Sku, int Available, int Limit, bool Quarantined);
    public sealed record Request(int Quantity, string Note);

    static Transition<Stock, Request, string> Model(bool subtract = true, bool unsupported = false) =>
        TransitionAuthoring.Create<Stock, Request, string>(ObjectEntityDefinition.For<Stock>(new("stock")).Shape,
            new("reserve"), new("1"), t =>
            {
                t.Requires(new("positive"), (s, r) => r.Quantity > 0, (s, r) => "invalid");
                t.Requires(new("quarantine"), (s, r) => !s.Quarantined, (s, r) => "quarantine");
                t.Requires(new("limit"), (s, r) => r.Quantity <= s.Limit, (s, r) => "limit");
                t.Requires(new("stock"), (s, r) => s.Available >= r.Quantity, (s, r) => "short");
                if (unsupported)
                    t.Requires(new("compound"), (s, r) => r.Quantity > 1 && r.Quantity < 9, (s, r) => "compound");
                if (subtract) t.Set(new("decrement"), s => s.Available, (s, r) => s.Available - r.Quantity);
                t.Return(new("reserved"), TransitionOutcomeDisposition.Applied, "reserved");
            });

    [Fact]
    public void OfflineAcceptanceIsIndependentOfBooleanOutcome()
    {
        var item = new DomainModelBuilder().Entity<Stock>("test/stock");
        var take = item.Transition<Request, bool>(new("test/take"), new("1"), t => t
            .Requires((s, r) => r.Quantity > 0 && r.Quantity <= s.Available, (_, _) => false)
            .Set(s => s.Available, (s, r) => s.Available - r.Quantity)
            .Return(false));
        var probe = TransitionAssurance.Prepare(take);
        var before = new Stock("widget", 2, 3, false);
        var applied = probe.Execute(before, new(1, ""), new("apply"));
        var rejected = probe.Execute(before, new(3, ""), new("reject"));
        Assert.True(applied.IsAccepted);
        Assert.Equal(TransitionDecisionKind.Applied, applied.Kind);
        Assert.False(applied.Outcome);
        Assert.Equal(1, applied.State.Available);
        Assert.False(rejected.IsAccepted);
        Assert.Equal(rejected.Decision.Kind, rejected.Kind);
        Assert.False(rejected.Outcome);
        Assert.Equal(before, rejected.State);
    }

    [Fact]
    public void Sequence_selection_carries_state_through_acceptance_and_rejection()
    {
        var probe = TransitionAssurance.ForSequences<Stock>()
            .Commands(Model(), new[] { new Request(1, ""), new Request(2, "") }, r => $"take-{r.Quantity}");
        probe.RequireScenario("take-2", "take-2", "take-1");
        var options = new SequenceSelectionOptions
        {
            MaxSequences = 3, MaxStepsPerSequence = 3
        };
        var seed = new Stock("one", 3, 3, false);
        var suite = probe.SelectSequences(seed, options);
        Assert.Equal(3, suite.Sequences.Length);
        var required = suite.Sequences[0];
        Assert.Equal(new[] { "take-2", "take-2", "take-1" }, required.Commands.ToArray());
        var trace = probe.ExecuteSequence(seed, required.Commands).ToArray();
        Assert.Equal(new[] { 1, 1, 0 }, trace.Select(s => s.State.Available));
        Assert.Equal(new[] { true, false, true }, trace.Select(s => s.IsAccepted));
        Assert.Contains(required.CoveredGoals, g => g.Previous is { Command: "take-2", Changed: false }
            && g.Current is { Command: "take-1", Changed: true });
        Assert.Contains(required.CoveredGoals, g => g.Previous is { Command: "take-2", Changed: true }
            && g.Current is { Command: "take-2", Changed: false });
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(suite),
            System.Text.Json.JsonSerializer.Serialize(probe.SelectSequences(seed, options)));
    }

    [Fact]
    public void Sequence_search_bounds_and_invalid_scenarios_are_explicit()
    {
        var probe = TransitionAssurance.ForSequences<Stock>().Command("take", Model(), new Request(1, ""));
        var seed = new Stock("one", 1, 1, false);
        var options = new SequenceSelectionOptions { MaxSequences = 2, MaxStepsPerSequence = 3, MaxCandidates = 2 };
        var suite = probe.SelectSequences(seed, options);
        Assert.True(suite.SearchTruncated);
        Assert.Equal(2, suite.CandidateCount);
        Assert.Single(suite.Sequences);
        Assert.Empty(suite.UncoveredGoals);
        Assert.Throws<ArgumentException>(() => probe.Command("take", Model(), new Request(2, "")));
        Assert.Throws<ArgumentException>(() => probe.RequireScenario("unknown"));
        probe.RequireScenario("take", "take", "take");
        Assert.Throws<ArgumentException>(() => probe.SelectSequences(seed, options));
    }

    [Fact]
    public void Machine_binding_generates_mapped_states_crossed_with_guard_boundaries()
    {
        var machine = Machine.Define("stock", "1");
        var ready = machine.State("ready").Initial();
        var spent = machine.State("spent").Final();
        var consume = machine.Edge("consume").From(ready).To(spent).When((Stock state) => !state.Quarantined);
        var entity = new MachineDiscriminatorBinding<Stock, int>(machine.Build(), stock => stock.Available)
            .Map(ready, 1).Map(spent, 0).Bind(ObjectEntityDefinition.For<Stock>(new("stock")));
        var transition = TransitionAuthoring.Create<Stock, string>(entity.Shape, new("consume"), new("1"),
            t => t.Move(consume, (_, _) => "Unavailable").Return("Consumed"));
        var probe = TransitionAssurance.Prepare(transition);
        var result = probe.Execute(new("sku", 1, 4, false), new("case"));
        Assert.Equal("Consumed", result.Outcome);
        Assert.Equal(0, result.State.Available);
        Assert.Equal("consume", Assert.Single(result.Decision.MachineMovements).Edge.Value);
        var template = new Stock("sku", 1, 4, false);
        var cases = probe.GenerateCases(template, new() { MaxCases = 4 });
        Assert.Equal(4, cases.Length);
        Assert.Equal(4, cases.Select(c => (c.State.Available, c.State.Quarantined)).Distinct().Count());
        foreach (var c in cases)
        {
            Assert.Equal(template with { Available = c.State.Available, Quarantined = c.State.Quarantined }, c.State);
            var run = probe.Execute(c.State, Assert.Single(c.Commands.Inputs), new("case"));
            var shorthand = probe.Execute(c.State, new("case"));
            Assert.Equal(run.State, shorthand.State);
            Assert.Equal(run.Outcome, shorthand.Outcome);
            Assert.Equivalent(run.Decision, shorthand.Decision, strict: true);
            Assert.Equal(c.State.Available == 1 && !c.State.Quarantined, run.Decision.IsAccepted);
        }
        Assert.Throws<InvalidOperationException>(() => probe.GenerateCases(template, new() { MaxCases = 3 }));
    }

    [Fact]
    public void Action_cases_include_first_repeat_disallowed_and_guarded_commands()
    {
        var machine = Machine.Define("packing", "1");
        var draft = machine.State("draft").Initial();
        var submitted = machine.State("submitted");
        var packed = machine.State("packed");
        machine.Edge("submit").From(draft).To(submitted);
        var pack = machine.Action("pack");
        pack.Edge().From(submitted).To(packed).When((Stock stock, Request request) => request.Quantity >= 5);
        pack.Edge("again").From(packed).To(packed).When((Stock stock, Request request) => true);
        var entity = new MachineDiscriminatorBinding<Stock, int>(machine.Build(), stock => stock.Available)
            .Map(draft, 0).Map(submitted, 1).Map(packed, 2).Bind(ObjectEntityDefinition.For<Stock>(new("stock")));
        var transition = TransitionAuthoring.Create<Stock, Request, bool>(entity.Shape, new("pack"), new("1"),
            t => t.Move(pack, (_, _) => false).Return(true));
        var probe = TransitionAssurance.Prepare(transition);
        var cases = probe.GenerateCases(new("id", 0, 9, false), new(5, "keep"), new() { MaxCases = 30 });
        Assert.Equal(new[] { 0, 1, 2 }, cases.Select(c => c.State.Available).Order());
        foreach (var c in cases)
        {
            Assert.Contains(c.Commands.Inputs, input => input.Quantity == 4);
            Assert.Contains(c.Commands.Inputs, input => input.Quantity == 5);
            foreach (var input in c.Commands.Inputs)
            {
                Assert.Equal("keep", input.Note);
                var result = probe.Execute(c.State, input, new("case"));
                var accepted = c.State.Available == 2 || c.State.Available == 1 && input.Quantity >= 5;
                Assert.Equal(accepted, result.Outcome);
                Assert.Equal(accepted ? 2 : c.State.Available, result.State.Available);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unsupported_machine_bindings_and_edge_guards_report_setup_diagnostics(bool predicateBinding)
    {
        var machine = Machine.Define("stock", "1");
        var ready = machine.State("ready").Initial();
        var spent = machine.State("spent").Final();
        var consume = machine.Edge("consume").From(ready).To(spent)
            .When((Stock state, Request input) => input.Note == "release");
        var definition = machine.Build();
        var entity = ObjectEntityDefinition.For<Stock>(new("stock"));
        var bound = predicateBinding
            ? new MachinePredicateBinding<Stock, Request>(definition)
                .State(ready, stock => !stock.Quarantined).State(spent, stock => stock.Quarantined).Bind(entity)
            : new MachineDiscriminatorBinding<Stock, int>(definition, stock => stock.Available)
                .Map(ready, 1).Map(spent, 0).Bind(entity);
        var transition = TransitionAuthoring.Create<Stock, Request, string>(bound.Shape, new("consume"), new("1"),
            t => t.Move(consume, (_, _) => "Rejected").Return("Consumed"));
        var probe = TransitionAssurance.Prepare(transition);
        var error = Assert.Throws<TransitionInputGenerationException>(() => probe.EnsureGenerationSupported());
        Assert.Equal(error.Diagnostic, probe.GenerationDiagnostic);
        if (predicateBinding) Assert.Contains("discriminator", error.Message);
        else Assert.Equal("consume", error.Node.Value);
    }

    [Fact]
    public void Parameterless_offline_execution_accepts_no_change()
    {
        var entity = ObjectEntityDefinition.For<Stock>(new("stock"));
        var transition = TransitionAuthoring.Create<Stock, string>(entity.Shape,
            new("inspect"), new("1"), t => t.Return(new("observed"), TransitionOutcomeDisposition.NoChange, "Observed"));
        var before = new Stock("sku", 1, 4, false);
        var runner = OfflineTransition.Prepare(transition);
        Assert.True(runner.CanApply(before));
        var result = runner.Execute(before, new("case"));
        Assert.True(result.Decision.IsAccepted);
        Assert.Equal(before, result.State);
        Assert.Equal("Observed", result.Outcome);

        var probe = TransitionAssurance.Prepare(transition);
        var observed = probe.Execute(before, new("case"));
        Assert.Equivalent(result.Decision, observed.Decision, strict: true);
        Assert.Equal(result.State, observed.State);
        Assert.Equal(result.Outcome, observed.Outcome);
    }

    [Fact]
    public void JointCasesCoverOverlapExactExhaustionAndIsolatedRejections()
    {
        var probe = TransitionAssurance.Prepare(Model());
        var ranges = new StateCaseOptions<Stock>().Range(s => s.Available, 0, 8).Range(s => s.Limit, 1, 8);
        var cases = probe.GenerateCases(new("sku", 4, 4, false), new(0, "keep"), ranges);
        var observations = (from groupOfCases in cases from command in groupOfCases.Commands.Inputs
            let state = groupOfCases.State
            select (state, command, outcome: probe.Execute(state, command, new("case")).Outcome)).ToArray();
        Assert.Contains(observations, c => c.state.Quarantined && c.command.Quantity > c.state.Limit && c.outcome == "quarantine");
        Assert.Contains(observations, c => c.command.Quantity == c.state.Available && c.outcome == "reserved");
        Assert.Contains(observations, c => c.outcome == "short");
        Assert.Contains(observations, c => c.outcome == "limit");
        Assert.All(observations, c => Assert.Equal("keep", c.command.Note));
        Assert.All(cases, group => Assert.Equal("sku", group.State.Sku));
    }

    static TransitionProbe<Stock, Request, string> StateComparisons() =>
        TransitionAssurance.Prepare(TransitionAuthoring.Create<Stock, Request, string>(
            ObjectEntityDefinition.For<Stock>(new("stock")).Shape, new("inspect"), new("1"), t => t
                .Requires(new("five"), (s, r) => s.Available >= 5, (s, r) => "small")
                .Requires(new("both"), (s, r) => s.Available <= s.Limit, (s, r) => "limit")
                .Return(new("ok"), TransitionOutcomeDisposition.Applied, "ok")));

    [Fact]
    public void StateOnlyComparisonsUseInteriorThresholdsAndBothFields()
    {
        var probe = StateComparisons();
        Assert.Null(probe.GenerationDiagnostic);
        probe.EnsureGenerationSupported();
        var options = new StateCaseOptions<Stock>().Range(s => s.Available, 0, 20).Range(s => s.Limit, 0, 20);
        var cases = probe.GenerateCases(new("fixed", 10, 12, false), new(1, ""), options);
        foreach (var threshold in new[] { 4, 5, 6 })
            Assert.Contains(cases, group => group.State.Available == threshold);
        foreach (var threshold in new[] { 9, 10, 11 })
            Assert.Contains(cases, group => group.State.Available == 10 && group.State.Limit == threshold);
        Assert.All(cases, group => Assert.Single(group.Commands.Inputs));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingOrOutOfRangeStateDomainIsCallerError(bool missing)
    {
        var options = new StateCaseOptions<Stock>().Range(s => s.Available, 0, 20);
        if (!missing) options.Range(s => s.Limit, 0, 3);
        Assert.Throws<ArgumentException>(() => StateComparisons().GenerateCases(new("s", 4, 4, false), new(1, ""), options));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StateInvariantFiltersBeforeChargingForCommands(bool admit)
    {
        var options = new StateCaseOptions<Stock> { ValidState = s => admit && s.Available == s.Limit }
            .Range(s => s.Available, 0, 8).Range(s => s.Limit, 0, 8);
        var probe = StateComparisons();
        if (admit)
        {
            var groups = probe.GenerateCases(new("s", 4, 4, false), new(1, ""), options);
            Assert.NotEmpty(groups);
            Assert.All(groups, g => Assert.Equal(g.State.Available, g.State.Limit));
        }
        else Assert.Contains("No candidate state", Assert.Throws<InvalidOperationException>(() =>
            probe.GenerateCases(new("s", 4, 4, false), new(1, ""), options)).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void JointBudgetReportsTheSameLimitBeforeOrPartwayThroughTheSecondState(int spare)
    {
        var probe = TransitionAssurance.Prepare(Model());
        var seed = new Stock("s", 4, 4, false);
        var input = new Request(0, "");
        int firstStateCount = probe.GenerateInputs(seed, input).Candidates.Length;
        Assert.True(firstStateCount > spare);
        int limit = firstStateCount + spare;
        var options = new StateCaseOptions<Stock> { MaxCases = limit }
            .Range(s => s.Available, 4, 4).Range(s => s.Limit, 4, 4);
        Assert.Equal($"Case budget {limit} exceeded.", Assert.Throws<InvalidOperationException>(() =>
            probe.GenerateCases(seed, input, options)).Message);
    }

    [Fact]
    public void FilteredStateAfterExactBudgetDoesNotChargeForCommands()
    {
        var probe = TransitionAssurance.Prepare(Model());
        var seed = new Stock("s", 4, 4, false);
        var input = new Request(0, "");
        var count = probe.GenerateInputs(seed, input).Candidates.Length;
        var options = new StateCaseOptions<Stock> { MaxCases = count, ValidState = s => !s.Quarantined }
            .Range(s => s.Available, 4, 4).Range(s => s.Limit, 4, 4);
        Assert.Equal(count, Assert.Single(probe.GenerateCases(seed, input, options)).Commands.Candidates.Length);
    }

    [Fact]
    public void RawAndTypedRangesShareOneEntryPerPath()
    {
        var options = new StateCaseOptions<Stock>().Range(Cohesive.Model.FieldPath.FromField("Limit"), 1, 8);
        var error = Assert.Throws<ArgumentException>(() => options.Range(s => s.Limit, 1, 4));
        Assert.Contains("already configured for state field 'Limit'", error.Message);
    }

    [Fact]
    public void UnsupportedGenerationDoesNotPreventExecution()
    {
        var probe = TransitionAssurance.Prepare(Model(unsupported: true));
        var state = new Stock("s", 4, 4, false);
        var input = new Request(2, "");
        Assert.Equal("reserved", probe.Execute(state, input, new("case")).Outcome);
        var diagnostic = Assert.IsType<TransitionGenerationDiagnostic>(probe.GenerationDiagnostic);
        Assert.Equal("compound", diagnostic.Node.Value);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Detail));
        var setup = Assert.Throws<TransitionInputGenerationException>(probe.EnsureGenerationSupported);
        var command = Assert.Throws<TransitionInputGenerationException>(() => probe.GenerateInputs(state, input));
        var joint = Assert.Throws<TransitionInputGenerationException>(() =>
            probe.GenerateCases(state, input, new StateCaseOptions<Stock>()));
        Assert.Equal(diagnostic, setup.Diagnostic);
        Assert.Equal(setup.Message, command.Message);
        Assert.Equal(setup.Message, joint.Message);
        Assert.NotSame(setup, command);
        Assert.NotSame(command, joint);
    }

    public sealed record WideStock(long Available);

    [Fact]
    public void WideStateAndCompoundGuardsAreUnsupportedEvenWithoutRanges()
    {
        var wide = TransitionAuthoring.Create<WideStock, Request, bool>(
            ObjectEntityDefinition.For<WideStock>(new("wide")).Shape, new("check"), new("1"),
            t => t.Requires(new("wide"), (s, r) => s.Available > 1L, (s, r) => false)
                .Return(new("ok"), TransitionOutcomeDisposition.Applied, true));
        Assert.Equal("wide", Assert.Throws<TransitionInputGenerationException>(() =>
            TransitionAssurance.Prepare(wide).GenerateCases(new(2), new(1, ""), new StateCaseOptions<WideStock>())).Node.Value);
        Assert.Equal("compound", Assert.Throws<TransitionInputGenerationException>(() =>
            TransitionAssurance.Prepare(Model(unsupported: true)).GenerateCases(new("s", 4, 4, false), new(1, ""), new StateCaseOptions<Stock>())).Node.Value);
    }

    [Fact]
    public void BoundariesComeFromProductionGuardsAndRetainOtherInputFields()
    {
        var model = Model();
        var probe = TransitionAssurance.Prepare(model);
        var cases = probe.GenerateInputs(new("sku", 7, 4, false), new(0, "preserved"));
        Assert.Equal(model.Reference, cases.Reference);
        Assert.Equal(new[] { int.MinValue, -1, 0, 1, 3, 4, 5, 6, 7, 8, int.MaxValue },
            cases.Inputs.Select(x => x.Quantity).Order());
        Assert.All(cases.Inputs, input => Assert.Equal("preserved", input.Note));
        Assert.Equal(new[] { "positive", "quarantine", "limit", "stock" }, cases.InspectedNodes.Select(x => x.Value));
        Assert.True(cases.Inputs.SequenceEqual(probe.GenerateInputs(new("sku", 7, 4, false), new(0, "preserved")).Inputs));
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void ExtremeThresholdsDoNotWrap(int limit)
    {
        var cases = TransitionAssurance.Prepare(Model()).GenerateInputs(new("sku", limit, limit, false), new(0, ""));
        Assert.Contains(cases.Inputs, x => x.Quantity == limit);
        Assert.Contains(cases.Inputs, x => x.Quantity == (limit == int.MinValue ? limit + 1 : limit - 1));
        Assert.Equal(cases.Candidates.Length, cases.Inputs.Distinct().Count());
    }

    [Theory]
    [InlineData(0, "invalid", 7)]
    [InlineData(5, "limit", 7)]
    [InlineData(3, "reserved", 4)]
    public void TypedExecutionPreservesDomainOutcomes(int quantity, string outcome, int remaining)
    {
        var before = new Stock("sku", 7, 4, false);
        var result = TransitionAssurance.Prepare(Model()).Execute(before, new(quantity, ""), new("case"));
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(before with { Available = remaining }, result.State);
        Assert.Equal(7, before.Available);
    }

    [Fact]
    public void NoChangeIsObservableAndIndependentAssertionCanDetectOmittedEffect()
    {
        var before = new Stock("sku", 7, 4, false);
        var result = TransitionAssurance.Prepare(Model(subtract: false)).Execute(before, new(3, ""), new("case"));
        Assert.Equal(TransitionDecisionKind.NoChange, result.Decision.Kind);
        Assert.Equal("reserved", result.Outcome);
        Assert.NotEqual(before.Available - 3, result.State.Available);
    }

    public sealed record WideRequest(long Amount);

    [Fact]
    public void Int64InputIsNotSilentlyNarrowedWhenItsSeedFitsInt32()
    {
        var model = TransitionAuthoring.Create<Stock, WideRequest, bool>(
            ObjectEntityDefinition.For<Stock>(new("stock")).Shape, new("wide"), new("1"),
            t => t.Requires(new("positive"), (s, r) => r.Amount > 0L, (s, r) => false)
                .Return(new("accepted"), TransitionOutcomeDisposition.Applied, true));
        Assert.ThrowsAny<NotSupportedException>(() => TransitionAssurance.Prepare(model)
            .GenerateInputs(new("sku", 7, 4, false), new(0)));
    }

    [Fact]
    public void NoGuardsReturnsOnlySeedWithoutInventingCoverage()
    {
        var model = TransitionAuthoring.Create<Stock, Request, bool>(
            ObjectEntityDefinition.For<Stock>(new("stock")).Shape, new("unguarded"), new("1"),
            t => t.Return(new("accepted"), TransitionOutcomeDisposition.Applied, true));
        var cases = TransitionAssurance.Prepare(model).GenerateInputs(new("sku", 7, 4, false), new(2, "seed"));
        Assert.Equal(new Request(2, "seed"), Assert.Single(cases.Inputs));
        Assert.Empty(cases.InspectedNodes);
    }

    [Fact]
    public void UnsupportedAndBudgetExhaustionNeverReturnPartialSuccess()
    {
        var state = new Stock("sku", 7, 4, true);
        var error = Assert.ThrowsAny<NotSupportedException>(() => TransitionAssurance.Prepare(Model(unsupported: true))
            .GenerateInputs(state, new(0, "")));
        Assert.Contains("compound", error.Message);
        var probe = TransitionAssurance.Prepare(Model());
        Assert.Throws<InvalidOperationException>(() => probe.GenerateInputs(state, new(0, ""), maxInputs: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.GenerateInputs(state, new(0, ""), maxInputs: 0));
    }
    [Fact]
    public void OfflineExecutionDoesNotRequireAnAssuranceRunner()
    {
        var model = Model();
        var direct = Cohesive.Transitions.Execution.OfflineTransition.Prepare(model);
        var probe = TransitionAssurance.Prepare(model);
        foreach (var quantity in new[] { 0, 3, 8 })
        {
            var state = new Stock("sku", 7, 4, false);
            var a = direct.Execute(state, new(quantity, ""), new("case"));
            var b = probe.Execute(state, new(quantity, ""), new("case"));
            Assert.Equal(a.State, b.State);
            Assert.Equal(a.Outcome, b.Outcome);
            Assert.Equal(a.Decision.Kind, b.Decision.Kind);
        }
    }

    [Fact]
    public void BoundsAreExplicitAndDeduplicationPreservesAllMotivatingNodes()
    {
        var cases = TransitionAssurance.Prepare(Model()).GenerateInputs(new("sku", 4, 4, false),
            new(1, "seed"), minimum: 1, maximum: 5);
        Assert.All(cases.Inputs, input => Assert.InRange(input.Quantity, 1, 5));
        var exact = Assert.Single(cases.Candidates.Where(x => x.Input.Quantity == 4));
        Assert.Contains(exact.MotivatingNodes, x => x.Value == "limit");
        Assert.Contains(exact.MotivatingNodes, x => x.Value == "stock");
        Assert.NotEmpty(cases.CoverageLimits);
        Assert.Throws<ArgumentOutOfRangeException>(() => TransitionAssurance.Prepare(Model())
            .GenerateInputs(new("sku", 4, 4, false), new(0, ""), minimum: 1));
    }

    public sealed record BooleanRequest(bool Enabled, int Other);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BooleanInputGuardsProposeBothValues(bool negate)
    {
        var model = TransitionAuthoring.Create<Stock, BooleanRequest, bool>(
            ObjectEntityDefinition.For<Stock>(new("stock")).Shape, new("boolean"), new("1"), t =>
            {
                if (negate) t.Requires(new("flag"), (s, r) => !r.Enabled, (s, r) => false);
                else t.Requires(new("flag"), (s, r) => r.Enabled, (s, r) => false);
                t.Return(new("accepted"), TransitionOutcomeDisposition.Applied, true);
            });
        var result = TransitionAssurance.Prepare(model).GenerateInputs(new("sku", 4, 4, false), new(false, 17));
        Assert.Equal(new[] { false, true }, result.Inputs.Select(x => x.Enabled));
        Assert.All(result.Candidates, c =>
        {
            Assert.Equal(17, c.Input.Other);
            Assert.Equal("flag", Assert.Single(c.MotivatingNodes).Value);
        });
    }

    [Fact]
    public void UnsupportedDiagnosticsAreStructuredAndAttributed()
    {
        var error = Assert.Throws<TransitionInputGenerationException>(() =>
            TransitionAssurance.Prepare(Model(unsupported: true)).GenerateInputs(new("sku", 4, 4, false), new(0, "")));
        Assert.Equal("assurance.inputs.unsupported", error.Code);
        Assert.Equal("compound", error.Node.Value);
    }

    [Theory]
    [InlineData(TransitionOutcomeDisposition.NoChange, TransitionDecisionKind.NoChange)]
    [InlineData(TransitionOutcomeDisposition.DomainRejected, TransitionDecisionKind.DomainRejected)]
    public void TypedOfflineExecutionRetainsExplicitNoChangeAndRejection(TransitionOutcomeDisposition disposition, TransitionDecisionKind kind)
    {
        var model = TransitionAuthoring.Create<Stock, Request, string>(
            ObjectEntityDefinition.For<Stock>(new("stock")).Shape, new("decision"), new("1"),
            t => t.Return(new("outcome"), disposition, "authored"));
        var before = new Stock("sku", 7, 4, true);
        var runner = Cohesive.Transitions.Execution.OfflineTransition.Prepare(model);
        var result = runner.Execute(before, new(3, ""), new("case"));
        Assert.Equal(result.Decision.IsAccepted, runner.CanApply(before, new(3, "")));
        Assert.Equal(kind, result.Decision.Kind);
        Assert.Equal(before, result.State);
        Assert.Equal("authored", result.Outcome);
    }

}
