extern alias analyzers;

using System.Collections.Immutable;
using System.Reflection;
using analyzers::Cohesive.Analyzers;
using Cohesive.Processes.Authoring;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cohesive.Tests.Analyzers;

/// <summary>Compile-time coverage for C# Process computation-expression generation.</summary>
public sealed class ProcessComputationGeneratorCompileTimeTests
{
    [Theory]
    [InlineData("if (a.Row == null) return 0; var units = a.Row.Units; var alias = units; return alias;", 1)]
    [InlineData("if (a.Row == null) return 0; var units = b.Row!.Units; return units;", 0)]
    [InlineData("if (a.Row == null) return 0; return a.Row.Units;", 1)]
    [InlineData("if (null != a.Row) return a.Row.Units; return 0;", 1)]
    [InlineData("if (a.Row == null) return 0; else return a.Row.Units;", 1)]
    [InlineData("if (a.Row != null) { if (a.Row.Held) return 0; return a.Row.Units; } return 0;", 2)]
    [InlineData("if (a.Row == null) return 0; return p.RequireValue(a.Row.Units);", 1)]
    [InlineData("if (a.Row == null) return 0; if (a.Row.State == Status.Open) return 1; return 0;", 1)]
    [InlineData("if (a.Row == null) return 0; return b.Row!.Units;", 0)]
    [InlineData("if (a.Row != null) return 0; return a.Row!.Units;", 0)]
    [InlineData("if (a.Row != null) { if (input == 0) return 0; } return a.Row!.Units;", 0)]
    [InlineData("if (a.Row == null) return 0; if (a.Row.Note == null) return 0; return 1;", 0)]
    public void PresenceFollowsOnlyTheGuardedOutput(string body, int assertions)
    {
        var result = RunGenerator(CreateCompilation($$"""
            using Cohesive.Processes.Authoring;
            using Cohesive.Relations.Authoring;
            public enum Status { Open, Closed }
            public record Data(int Units, bool Held, Status State, string? Note);
            public partial class Commands
            {
                readonly ProcessQuery<int, QueryMatch<Data>> Match = null!;
                void Declare()
                {
                    Process.Atomic<int, int>("Probe", async (p, input) =>
                    {
                        var a = await p.Query(Match, input);
                        var b = await p.Query(Match, input);
                        {{body}}
                    });
                }
            }
            """), out var compilation);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var code = Assert.Single(Assert.Single(result.Results).GeneratedSources).SourceText.ToString();
        Assert.Equal(assertions, code.Split("ExprFunctionNames.RequireValue").Length - 1);
    }

    [Theory]
    [InlineData("dynamicName", "async (p, input) => { return input; }", "COHPC002")]
    [InlineData("\"class\"", "async (p, input) => { return input; }", "COHPC002")]
    [InlineData("\"Order\"", "async (p, input) => input", "COHPC002")]
    [InlineData("\"Order\"", "async (p, input) => { while (true) return input; }", "COHPC003")]
    public void AtomicLambdaRejectsInvalidDeclarations(string name, string body, string diagnostic)
    {
        var result = RunGenerator(CreateCompilation($$"""
            using Cohesive.Processes.Authoring;
            public partial class Commands
            {
                string dynamicName = "Order";
                void Declare()
                {
                    Process.Atomic<string, string>({{name}}, {{body}});
                }
            }
            """), out _);
        Assert.Contains(result.Diagnostics, d => d.Id == diagnostic && d.Location.IsInSource);
        Assert.Empty(Assert.Single(result.Results).GeneratedSources);
    }

    [Fact]
    public void AtomicLambdasDeriveQualifiedIdentitiesAndRejectDuplicateNames()
    {
        var result = RunGenerator(CreateCompilation("""
            using Cohesive.Processes.Authoring;
            namespace Shop;
            public partial class Commands
            {
                void Declare()
                {
                    Process.Atomic<string, string>("Order", async (p, input) => { return input; });
                    Process.Atomic<string, string>("Order", async (p, input) => { return input; });
                }
            }
            """), out var compilation);
        Assert.Contains(result.Diagnostics, d => d.Id == "COHPC002");
        var code = Assert.Single(Assert.Single(result.Results).GeneratedSources).SourceText.ToString();
        Assert.Contains("Shop.Commands.Order", code);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    const string OpenScope = """var scope = process.Scope("one", Bindings, "review").CompensateOnFailure();""";
    const string Register = """var first = await scope.Effect(Call, input, Call, "refused");""";
    const string Finish = """await scope.Effect(Call, input, "refused");""";
    const string CloseScope = "await scope.Complete();";
    const string Cancellable = """var scope = process.Scope("one", Bindings, "review").CompensateOnCancellation("cancelled");""";
    const string OpenChild = """var child = scope.Nested("payment");""";
    const string ChildEffect = """var receipt = await child.Effect(Call, input, Call, "refused");""";
    const string CloseChild = "await child.Complete();";
    const string OpenExtra = """var extra = child.Nested("add-on");""";
    const string ExtraEffect = """var item = await extra.Effect(Call, input, Call, "refused");""";
    const string CloseExtra = "await extra.Complete();";
    const string ParallelEffects = """await scope.Parallel([scope.Branch("one", Call, input, Call), scope.Branch("two", Call, input, Call)], input);""";
    const string PlainEffect = "var reply = await process.Effect<string>(Outbound, Completed, input);";

    static string ScopeSource(string body) => $$"""
        using Cohesive.Execution;
        using Cohesive.Processes.Authoring;
        using Cohesive.Processes.IR;
        [Process("test/scope", revision: "1")]
        public sealed partial class ScopedProcess : ProcessModel<string, string>
        {
            static DurableRequestBindingCatalog Bindings => null!;
            static RequestProtocol<string, string> Call => null!;
            static RequestContractReference Outbound => null!;
            static ExecutionDefinitionReference Transition => null!;
            static DomainEventContractReference Event => null!;
            static SignalContractReference Signal => null!;
            static ReplyContractReference Response => null!;
            static ProcessRequestObligation Obligation => null!;
            static string NonPortable(string input) => input;
            static RequestTerminalOutcomeId Completed => new("completed");
            static ExecutionDefinitionReference Child => null!;
            static ProcessChildOutcomeMapping Mapping => new(new("ok"), new("failed"), new("cancelled"), new("terminated"));
            protected override async ProcessTask<string> Execute(ProcessContext process, string input)
            {
                {{body}}
            }
        }
        """;

    [Theory]
    [InlineData(OpenScope + "var other = process.Scope(\"two\", Bindings, \"review\");", "one compensation scope")]
    [InlineData("if (input == \"x\") { " + OpenScope + " }", "root Process body")]
    [InlineData("var scope = process.Scope(\"one\", Bindings, 42);", "intervention result")]
    [InlineData("var scope = process.Scope(input, Bindings, \"review\");", "stable nonempty name")]
    [InlineData("var scope = process.Scope(\" \", Bindings, \"review\");", "stable nonempty name")]
    [InlineData(OpenScope, "register at least one")]
    [InlineData(OpenScope + "await scope.Parallel([], input);", "at least two inline branches")]
    [InlineData(OpenScope + "await scope.Parallel([scope.Branch(input, Call, input, Call), scope.Branch(input, Call, input, Call)], input);", "unique, constant")]
    [InlineData(OpenScope + """await scope.Parallel([scope.Branch("x", Call, input, Call), scope.Branch("x", Call, input, Call)], input);""", "unique, constant")]
    [InlineData(OpenScope + OpenChild + """await child.Parallel([scope.Branch("x", Call, input, Call), child.Branch("y", Call, input, Call)], input);""", "active scope")]
    [InlineData(OpenScope + "if (input == default) { " + ParallelEffects + " }", "straight-line")]
    [InlineData(Cancellable + Register + Finish, "only paired Request effects")]
    [InlineData(Cancellable + Register + "await process.DurableCut();", "only paired Request effects")]
    [InlineData("var scope = process.Scope(\"one\", Bindings, input).CompensateOnCancellation(input).CompensateOnCancellation(input);",
        "duplicate cancellation policy")]
    [InlineData(OpenScope + Register + "var child = scope.Nested(\"pay\").CompensateOnFailure();", "inherit the root")]
    [InlineData(OpenScope + OpenChild + Register, "scope 'scope' has active child 'child'")]
    [InlineData(OpenScope + OpenChild + OpenExtra + ChildEffect, "scope 'child' has active child 'extra'")]
    [InlineData(OpenScope + OpenChild + OpenExtra + CloseScope, "scope 'scope' has active child 'child'")]
    [InlineData(OpenScope + OpenChild + OpenExtra + "await child.Compensate();", "scope 'child' has active child 'extra'")]
    [InlineData(OpenScope + OpenChild + OpenExtra + ExtraEffect + CloseExtra + CloseExtra, "scope 'extra' is already complete")]
    [InlineData(OpenScope + OpenChild + OpenExtra + ExtraEffect + "await extra.Compensate();" + CloseChild,
        "nested scope 'child' must own at least one")]
    [InlineData(OpenScope + OpenChild + OpenExtra + ExtraEffect, "before returning")]
    [InlineData(OpenScope + OpenChild + CloseScope, "active child")]
    [InlineData(OpenScope + OpenChild + CloseChild, "must own at least one")]
    [InlineData(OpenScope + OpenChild + ChildEffect, "before returning")]
    [InlineData(OpenScope + OpenChild + ChildEffect + CloseChild + CloseChild, "already complete")]
    [InlineData(OpenScope + OpenChild + ChildEffect + CloseChild + "var next = scope.Nested(\"payment\");", "unique")]
    [InlineData(OpenScope + "var child = scope.Nested(input);", "constant names")]
    [InlineData(OpenScope + OpenChild + "await child.Effect(Call, input, input);", "needs a receipt")]
    [InlineData(OpenScope + "if (input == \"x\") { " + OpenChild + " }", "open a nested scope")]
    [InlineData(OpenScope + OpenChild + ChildEffect + "if (input == \"x\") { " + CloseChild + " }", "close a nested scope")]
    [InlineData("var scope = process.Scope(\"one\", Bindings, input);" + OpenChild + ChildEffect,
        "use CompensateOnFailure", "return process.Fail(input);")]
    [InlineData(OpenScope + CloseScope, "Complete requires a prior")]
    [InlineData(OpenScope + Register + "if (input == \"close\") { " + CloseScope + " }", "complete the scope in the straight-line")]
    [InlineData(OpenScope + Register + CloseScope + CloseScope, "already complete")]
    [InlineData(OpenScope + Register + CloseScope + Finish, "already complete")]
    [InlineData(OpenScope + Register + CloseScope + "var other = await scope.Effect(Call, input, Call, input);", "already complete")]
    [InlineData(OpenScope + Register + CloseScope + "await scope.Compensate();", "already complete")]
    [InlineData(OpenScope + Register + CloseScope + "if (input == \"fail\") { await scope.Compensate(); return input; }", "already complete")]
    [InlineData(OpenScope + "if (input == \"yes\") { " + Register + " }", "straight-line")]
    [InlineData(OpenScope + "await scope.Compensate();", "prior committed")]
    [InlineData(OpenScope + Register + "await scope.Compensate(); if (input == \"yes\") return first;", "follow Compensate")]
    [InlineData(OpenScope + Register + Finish, "successful return", "return process.Fail(input);")]
    [InlineData(OpenScope + Register + Finish + "await scope.Compensate();", "successful return")]
    [InlineData(OpenScope + "var first = await scope.Effect(Call, input, Call, \"refused\", id: new(\"same\")); " +
        "await scope.Effect(Call, input, \"refused\", id: new(\"same\"));", "more than once")]
    [InlineData(OpenScope + "await scope.Effect(Call, input, Call, \"refused\");", "bind a compensable receipt")]
    [InlineData(OpenScope + "var ignored = scope.Compensate();", "must be awaited")]
    [InlineData(OpenScope + Register + "if (input == \"x\") await process.ContinueAt(new(\"target\"));", "sequential control flow")]
    [InlineData(OpenScope + Register + "async ProcessTask A() { await process.DurableCut(); } " +
        "async ProcessTask B() { await process.DurableCut(); } await process.ForkJoin(new ExecutionNodeId(\"fork\"), A(), B());", "sequential control flow")]
    [InlineData(OpenScope + Register + "await process.Transition(Transition, input, input);" + Finish, "cannot compensate")]
    [InlineData(OpenScope + Register + "var outcome = await process.Transition<bool>(Transition, input, input);" + Finish, "cannot compensate")]
    [InlineData(OpenScope + Register + "var outcome = await process.TransitionWithReceipt<bool, string>(Transition, input, input);" + Finish, "cannot compensate")]
    [InlineData(OpenScope + Register + "await process.EmitEvent(Event, input);" + Finish, "cannot compensate")]
    [InlineData(OpenScope + Register + "if (input == \"x\") await process.SendSignal(Signal, input, input);" + Finish, "cannot compensate")]
    [InlineData(OpenScope + Register + "await process.Reply(Response, Obligation, input);" + Finish, "cannot compensate")]
    [InlineData(OpenScope + Register + PlainEffect + Finish, "scope.Effect")]
    [InlineData(OpenScope + Register + "if (input == \"x\") { " + PlainEffect + " }" + Finish, "scope.Effect")]
    [InlineData(OpenScope + Register + "async ProcessTask Done(string value) {} " +
        "await process.Effect(Outbound, input, [process.Outcome<string>(Completed, Done)]);" + Finish, "scope.Effect")]
    [InlineData(OpenScope + Register + """
        async ProcessTask A(string value) {}
        async ProcessTask B(string value) {}
        async ProcessTask C(string value) {}
        async ProcessTask D(string value) {}
        await process.InvokeProcess(process: Child, contract: Outbound, outcomeMapping: Mapping, input: input,
            purpose: ProcessChildPurpose.Work, cancellation: ProcessChildCancellationPolicy.Propagate,
            outcomes: [process.Outcome<string>(Mapping.Completed, A), process.Outcome<string>(Mapping.Failed, B),
                process.Outcome<string>(Mapping.Cancelled, C), process.Outcome<string>(Mapping.Terminated, D)]);
        """, "child Process invocations")]
    [InlineData(OpenScope + Register + """
        async ProcessTask Failed() {}
        await process.ForEachPartition<string, string>(partitions: new[] { input }, progressIdentity: x => x,
            process: Child, contract: Outbound, outcomeMapping: Mapping, childInput: x => x,
            limits: new ProcessWorkLimits(10, 2, 2), failure: ProcessPartitionFailurePolicy.FailFast,
            capacityIdentity: null, capacityDomains: [], cancellation: ProcessChildCancellationPolicy.Propagate,
            failed: Failed);
        """, "sequential control flow")]
    [InlineData(OpenScope + Register + """
        async ProcessTask<string> Observe() { var observed = await process.Effect<string>(Outbound, Completed, input); return observed; }
        async ProcessTask Exhausted() {}
        async ProcessTask Stalled() {}
        var last = await process.RepeatAcrossActivation(occurrence: Observe(), continueWhen: x => false,
            progress: x => x, policy: new ProcessRecurrencePolicy(3, 1), exhausted: Exhausted, stalled: Stalled);
        """, "sequential control flow")]
    public void CompensationScopesRejectUnsafeControlFlow(string body, string expected, string exit = "return input;")
    {
        var result = RunGenerator(CreateCompilation(ScopeSource(body + exit)), out _);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.True(diagnostic.Id is "COHPC003" or "COHPC007");
        Assert.Contains(expected, diagnostic.GetMessage());
        Assert.All(result.Results, generator => Assert.Null(generator.Exception));
    }

    [Theory]
    [InlineData("outcome", "Request outcome 'Done' has no terminal outcome")]
    [InlineData("identity", "Request outcome 'Done' has an empty terminal identity")]
    [InlineData("match", "Match requires a value to select an arm")]
    [InlineData("constant", "Constant requires a value")]
    public void IncompleteLoweringInputsKeepTheirSourceDiagnostic(string missing, string expected)
    {
        // Supply an invocation with no arguments directly, bypassing the parser's
        // signature checks. Valid authoring normally cannot reach these guards.
        var compilation = CreateCompilation("class Sample { void Constant() {} void Run() { Constant(); } }");
        var tree = compilation.SyntaxTrees.Single();
        var syntax = tree.GetRoot().DescendantNodes().Single(node => node.IsKind(SyntaxKind.InvocationExpression));
        var call = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.Operations.IInvocationOperation>(
            compilation.GetSemanticModel(tree).GetOperation(syntax));
        var diagnostics = new ProcessComputationSourceGenerator.LoweringDiagnostics("Run", Location.None);
        var valid = missing switch
        {
            "outcome" => diagnostics.TryTerminalOutcome(call, "Done", syntax, out _),
            "identity" => diagnostics.HasTerminalIdentity(" ", "Done", syntax),
            "match" => diagnostics.TryMatchValue(null, syntax, out _),
            "constant" => diagnostics.TryConstantValue(call, out _),
            _ => throw new ArgumentOutOfRangeException(nameof(missing))
        };
        Assert.False(valid);
        Assert.Equal("COHPC003", diagnostics.Error.Id);
        Assert.Equal(syntax.GetLocation(), diagnostics.Error.Location);
        Assert.Contains(expected, diagnostics.Error.GetMessage());
    }

    [Fact]
    public void LoweringFailureWithoutSpecificCausePointsToTheProcessMethod()
    {
        var method = CSharpSyntaxTree.ParseText("class P { void Run() {} }").GetRoot()
            .DescendantTokens().Single(token => token.ValueText == "Run");
        var diagnostics = new ProcessComputationSourceGenerator.LoweringDiagnostics("Run", method.GetLocation());
        Assert.Equal("COHPC003", diagnostics.Error.Id);
        Assert.Equal(method.GetLocation(), diagnostics.Error.Location);
        Assert.Contains("could not lower the Process definition", diagnostics.Error.GetMessage());
    }

    [Theory]
    [InlineData("var scope = process.Scope(\"one\", Bindings, NonPortable(input));" + Register + Finish)]
    [InlineData(OpenScope + "var first = await scope.Effect(Call, NonPortable(input), Call, input);" + Finish)]
    [InlineData("async ProcessTask Done(string value) { await process.EmitEvent(Event, NonPortable(value)); } " +
        "await process.Effect(Outbound, input, [process.Outcome<string>(Completed, Done)]);")]
    public void LoweringReportsOnlyTheOriginalExpressionError(string body)
    {
        var result = RunGenerator(CreateCompilation(ScopeSource(body + "return input;")), out _);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("COHPC004", diagnostic.Id);
        var source = diagnostic.Location.SourceTree!.GetText().GetSubText(diagnostic.Location.SourceSpan);
        Assert.StartsWith("NonPortable(", source.ToString());
        Assert.Empty(Assert.Single(result.Results).GeneratedSources);
    }

    [Fact]
    public void CompensationScopeRejectsUnscopedTypedEffectEvenWithAnExhaustiveSwitch()
    {
        var source = TypedEffectSource("""
            case Accepted(var accepted):
                return accepted.SubmissionId;
            case Rejected(var failure):
                return process.Fail(failure.Reason);
            """, beforeEffect: """
                var scope = process.Scope("submission", Bindings, "review").CompensateOnFailure();
                var receipt = await scope.Effect(Call, input.DatasetId, Call, "refused");
                """);
        var result = RunGenerator(CreateCompilation(source), out _);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("COHPC003", diagnostic.Id);
        Assert.Contains("scope.Effect", diagnostic.GetMessage());
    }

    [Fact]
    public void CompensationScopePermitsRequestsBeforeOpeningInAnExternalAssembly()
    {
        var source = ScopeSource(PlainEffect + "await process.EmitEvent(Event, reply);" +
            OpenScope + Register + "await process.DurableCut();" + Finish + "return reply;");
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("")]
    [InlineData(Finish)]
    public void CompensationScopeCompletionRestoresOrdinaryProcessOperations(string finalEffect)
    {
        var source = ScopeSource(OpenScope + Register + finalEffect + CloseScope + PlainEffect + """
            await process.EmitEvent(Event, first);
            await process.SendSignal(Signal, input, reply);
            await process.Transition(Transition, input, input);
            return process.Fail(reply);
            """);
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Fact]
    public void CompensationScopeCanReplyToAnInboundRequestAfterCompletion()
    {
        var source = ScopeSource(OpenScope + Register + Finish + CloseScope + """
            async ProcessTask OnRequest(string value, ProcessRequestObligation request)
            {
                await process.Reply(Response, request, first);
            }

            await process.AwaitMatch(
                clauses: [process.Request<string>(Outbound, OnRequest, priority: 10)],
                arbitration: ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                lateInput: ProcessAwaitInputDisposition.Observe,
                staleInput: ProcessAwaitInputDisposition.Reject,
                duplicateInput: ProcessAwaitInputDisposition.ReusePriorDisposition,
                missingTarget: ProcessAwaitMissingTargetDisposition.DeadLetter,
                retentionHorizon: System.TimeSpan.FromDays(7));
            return input;
            """);
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        Assert.Contains(".Reply(", Assert.Single(Assert.Single(result.Results).GeneratedSources).SourceText.ToString());
    }

    [Fact]
    public void CompensationScopeCapturesNestedBoundariesWithoutEmittingReceiptCounts()
    {
        var source = ScopeSource(OpenScope + Register + OpenChild + ChildEffect + OpenExtra + ExtraEffect +
            CloseExtra + "await child.Compensate();" + Finish + "return input;");
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var code = Assert.Single(Assert.Single(result.Results).GeneratedSources).SourceText.ToString();
        Assert.Contains("""__scope.BeginNested("payment")""", code);
        Assert.Contains("""__scope.BeginNested("add-on")""", code);
        Assert.Contains("""__scope.CompleteNested("add-on")""", code);
        Assert.Contains("""__scope.CompensateNested("payment")""", code);
    }

    [Theory]
    [InlineData(OpenScope, 132)]
    [InlineData(Cancellable, 154)] // One additional cancellation prefix per group.
    public void ParallelCompensationWarningIncludesEveryMemberAndPartialRefusalPath(string scope, int expected)
    {
        // 11 groups of two. Each group adds two conditional reversals and one
        // pair for every predecessor, giving 2 * (1 + ... + 11) requests.
        var source = ScopeSource(scope + string.Concat(Enumerable.Repeat(ParallelEffects, 11)) + "return input;");
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal("COHPC008", warning.Id);
        Assert.Contains($"{expected} corrective requests", warning.GetMessage());
    }

    [Theory]
    [InlineData("", 134)] // 105 refusal corrections, 15 late receipts and 14 shared prefixes.
    [InlineData(OpenChild + ChildEffect + OpenExtra + ExtraEffect + CloseExtra + "await child.Compensate();", 168)]
    public void CompensationScopeIncludesSharedCancellationRequestsInGraphWarning(string nested, int expected)
    {
        // With nesting, 134 refusal corrections + 2 detached + 17 late + 15 shared.
        // The final root effect reuses the prefix already built for the first child.
        var effects = Enumerable.Range(1, 14).Select(i => $"var r{i} = await scope.Effect(Call, input, Call, input);");
        var source = ScopeSource(Cancellable + string.Join("\n", effects) + nested + Register + "return input;");
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("COHPC008", diagnostic.Id);
        Assert.Contains($"{expected} corrective requests", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    public void CompensationScopeWarnsOnlyAbove128CorrectiveRequests(int failureAfter, bool warn)
    {
        // Sixteen refusal paths contribute 0 + ... + 15 = 120 corrections.
        // The conditional failure adds just the receipts available at that exit.
        var effects = Enumerable.Range(1, 16).Select(i =>
            $"var r{i} = await scope.Effect(Call, input, Call, input);" +
            (i == failureAfter ? "if (input == \"stop\") return process.Fail(input);" : ""));
        var source = ScopeSource(OpenScope + string.Join("\n", effects) + "return input;");
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        if (!warn)
        {
            Assert.Empty(result.Diagnostics);
            return;
        }
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("COHPC008", diagnostic.Id);
        Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("129 corrective requests", diagnostic.GetMessage());
    }

    [Fact]
    public void Type_tag_generates_an_instance_definition_using_instance_declarations()
    {
        var source = """
            using Cohesive.Execution;
            using Cohesive.Processes.Authoring;
            [Process(id: "test/instance", revision: "1")]
            public sealed partial class InstanceProcess : ProcessModel<string, string>
            {
                readonly ExecutionDefinitionReference query;
                public InstanceProcess(ExecutionDefinitionReference query) { this.query = query; }
                protected override async ProcessTask<string> Execute(ProcessContext process, string input)
                {
                    var result = await process.Query<string>(query, input);
                    return result;
                }
            }
            """;
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(result.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        Assert.Contains("CreateDefinition() => Define(Metadata)", result.Results.Single().GeneratedSources.Single().SourceText.ToString());
    }

    [Fact]
    public void Type_tag_accepts_primary_constructor_declaration_dependencies()
    {
        var source = """
            using Cohesive.Execution;
            using Cohesive.Processes.Authoring;
            [Process(id: "test/instance", revision: "1")]
            public sealed partial class InstanceProcess(ExecutionDefinitionReference query) : ProcessModel<string, string>
            {
                protected override async ProcessTask<string> Execute(ProcessContext process, string input)
                {
                    var result = await process.Query<string>(query, input);
                    return result;
                }
            }
            """;
        var result = RunGenerator(CreateCompilation(source), out var compilation);
        Assert.Empty(result.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        Assert.Contains("CreateDefinition() => Define(Metadata)", result.Results.Single().GeneratedSources.Single().SourceText.ToString());
    }

    [Theory]
    [InlineData("[Process(id: \"test\", revision: \"1\", recovery: (Cohesive.Processes.IR.ProcessRecoveryPolicy)99)]")]
    [InlineData("[Process(id: \"\", revision: \"1\")]")]
    [InlineData("[Process(id: \"test\", revision: \"\")]")]
    [InlineData("[Process(id: \"test\", revision: \"1\")][GenerateProcessDefinition(nameof(Execute))]")]
    public void Type_tag_rejects_invalid_or_ambiguous_identity(string attribute)
    {
        var source = $$"""
            using Cohesive.Processes.Authoring;
            {{attribute}}
            public sealed partial class InvalidProcess : ProcessModel<string, string>
            {
                protected override async ProcessTask<string> Execute(ProcessContext process, string input) { return input; }
            }
            """;
        var result = RunGenerator(CreateCompilation(source), out _);
        Assert.Contains(result.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.All(result.Results, generator => Assert.Null(generator.Exception));
    }

    [Theory]
    [InlineData("return process.Constant(input);", "cannot depend on runtime bindings")]
    [InlineData("var result = await process.TransitionWithReceipt<bool, string>(Transition, input, input, receiptRole: \"result\"); return result.Receipt;", "distinct binding roles")]
    [InlineData("object result = await process.TransitionWithReceipt<bool, string>(Transition, input, input); return input;", "retain the typed Transition result")]
    [InlineData("var result = await process.TransitionWithReceipt<bool, string>(Transition, input, input); return result;", "select Outcome or Receipt")]
    public void ReceiptAuthoringRejectsAmbiguousBindingsAndRuntimeConstants(string body, string expected)
    {
        var source = $$"""
            using Cohesive.Execution;
            using Cohesive.Processes.Authoring;
            [GenerateProcessDefinition(nameof(Run))]
            public static partial class InvalidReceiptProcess
            {
                static ExecutionDefinitionReference Transition => null!;
                static async ProcessTask<string> Run(ProcessContext process, string input)
                {
                    {{body}}
                }
            }
            """;
        var result = RunGenerator(CreateCompilation(source), out _);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.GetMessage().Contains(expected));
        Assert.All(result.Results, generator => Assert.Null(generator.Exception));
    }

    [Fact]
    public void Generator_LowersNaturalAwaitFlowAndFusesPureLocals()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ApproveCustomerProcess
                     {
                         private static ExecutionDefinitionReference CustomerByEmail => null!;
                         private static ExecutionDefinitionReference CustomerById => null!;
                         private static ExecutionDefinitionReference ApproveCustomer => null!;
                         private static RequestContractReference SendWelcome => null!;
                         private static RequestTerminalOutcomeId WelcomeSent => new("sent");

                         private static async ProcessTask<ApproveCustomerResult> Run(
                             ProcessContext process,
                             ApproveCustomerInput input)
                         {
                             var lookup = new CustomerLookup(input.Email);
                             var normalizedLookup = new CustomerLookup(lookup.Email);
                             var customerQuery = CustomerByEmail;
                             var customerId = await process.Query<CustomerId>(customerQuery, normalizedLookup);
                             var customer = await process.Read<Customer>(CustomerById, customerId);

                             if (customer.Status == "Suspended")
                                 return new ApproveCustomerResult(customer.Id, "rejected");

                             var transitionInput = new ApproveTransitionInput(input.Reason);
                             var approval = await process.Transition<Approval>(
                                 ApproveCustomer,
                                 customer.Id,
                                 transitionInput);
                             var subject = "Welcome " + approval.DisplayName;
                             var message = new WelcomeMessage(customer.Email, subject);
                             var delivery = await process.Effect<Delivery>(
                                 SendWelcome,
                                 WelcomeSent,
                                 message);
                             return new ApproveCustomerResult(customer.Id, delivery.Id);
                         }
                     }

                     public sealed record ApproveCustomerInput(string Email, string Reason);
                     public sealed record CustomerLookup(string Email);
                     public sealed record CustomerId(string Value);
                     public sealed record Customer(string Id, string Status, string Email);
                     public sealed record ApproveTransitionInput(string Reason);
                     public sealed record Approval(string DisplayName);
                     public sealed record WelcomeMessage(string Email, string Subject);
                     public sealed record Delivery(string Id);
                     public sealed record ApproveCustomerResult(string CustomerId, string Outcome);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = string.Join(
            Environment.NewLine,
            runResult.Results
                .SelectMany(static result => result.GeneratedSources)
                .Select(static result => result.SourceText.ToString()));
        var errors = outputCompilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToArray();

        Assert.Empty(errors);
        Assert.Contains("ProcessAuthoring.Create<", generated);
        Assert.Contains("__builder.EvaluateRelation", generated);
        Assert.Contains("__builder.InvokeTransition", generated);
        Assert.Contains("__builder.Request", generated);
        Assert.Contains("__builder.Choice", generated);
        Assert.Contains("ExprFunctionNames.Object", generated);
        Assert.Contains("ExprFunctionNames.Concat", generated);
        Assert.DoesNotContain("Compute", generated);
        Assert.DoesNotContain("System.Func", generated);
        Assert.DoesNotContain("async", generated);
    }

    [Fact]
    public void Generator_LowersDelegatingSecondaryRecordConstructorToCanonicalMembers()
    {
        var source = """
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class SecondaryConstructorProcess
                     {
                         private static async ProcessTask<Result> Run(ProcessContext process, Input input)
                         {
                             return new Result(input.Value, input);
                         }
                     }

                     public sealed record Input(string Value, string Label);

                     public sealed record Result(string First, string Second)
                     {
                         public Result(string renamed, Input source)
                             : this(source, renamed, marker: true)
                         {
                         }

                         private Result(Input source, string renamed, bool marker)
                             : this(source.Label, renamed)
                         {
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("Expr.Const(\"First\")", generated);
        Assert.Contains("Expr.Const(\"Second\")", generated);
        Assert.DoesNotContain("Expr.Const(\"renamed\")", generated);
        Assert.DoesNotContain("Expr.Const(\"source\")", generated);
    }

    [Fact]
    public void Generator_RejectsNonDelegatingSecondaryConstructorBeforeGeneration()
    {
        var source = """
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class SecondaryConstructorProcess
                     {
                         private static async ProcessTask<Result> Run(ProcessContext process, Input input)
                         {
                             return new Result(input.Value);
                         }
                     }

                     public sealed record Input(string Value);

                     public sealed record Result
                     {
                         public Result(string First)
                         {
                             this.First = First;
                         }

                         public string First { get; }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC004");

        Assert.Contains("must delegate through an analyzable this(...) constructor", diagnostic.GetMessage());
        Assert.Empty(runResult.Results.SelectMany(static result => result.GeneratedSources));
    }

    [Fact]
    public void Generator_LowersTypedOutboundInteractionsWithoutCallbacks()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class OutboundInteractionProcess
                     {
                         private static DomainEventContractReference Event => null!;
                         private static SignalContractReference Signal => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             await process.EmitEvent(
                                 Event,
                                 input.Value,
                                 nextRole: "published");
                             await process.SendSignal(
                                 Signal,
                                 input.Target,
                                 input.Value,
                                 nextRole: "sent");
                             return input.Value;
                         }
                     }

                     public sealed record Input(string Target, string Value);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.EmitEvent", generated);
        Assert.Contains("__builder.SendSignal", generated);
        Assert.Contains("emit-event-0", generated);
        Assert.Contains("send-signal-0", generated);
        Assert.Contains("\"published\"", generated);
        Assert.Contains("\"sent\"", generated);
        Assert.DoesNotContain("System.Func", generated);
        Assert.DoesNotContain("async", generated);
    }

    [Fact]
    public void Generator_RejectsRuntimeBoundInteractionContractsAtTheCallSite()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class RuntimeContractProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             await process.EmitEvent(input.Contract, input.Value);
                             return input.Value;
                         }
                     }

                     public sealed record Input(DomainEventContractReference Contract, string Value);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("exact semantic arguments", diagnostic.GetMessage());
        Assert.Equal(11, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsNonPortableSignalTargetsAtTheCallSite()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class NonPortableSignalTargetProcess
                     {
                         private static SignalContractReference Signal => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             await process.SendSignal(Signal, Guid.NewGuid(), input);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC004");

        Assert.Contains("Guid.NewGuid", diagnostic.GetMessage());
        Assert.Equal(14, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsMissingSignalTargetSemanticsAtTheArgument()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class MissingSignalTargetProcess
                     {
                         private static SignalContractReference Signal => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             await process.SendSignal(Signal, (string?)null, input);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("non-null semantic target", diagnostic.GetMessage());
        Assert.Equal(13, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_LowersTopLevelCancellationFinalizerDeclaration()
    {
        var compilation = CreateCompilation(CancellationFinalizerSource("""
            process.OnCancellation(Protocol, id: new("cancel/finalize"));
            """));
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.OnCancellation", generated);
        Assert.Contains("cancel/finalize", generated);
        Assert.DoesNotContain("System.Func", generated);
        Assert.Contains("ValueContract inputContract", generated);
        Assert.Contains("ValueContract resultContract", generated);
        Assert.Contains("inputContract: inputContract", generated);
        Assert.Contains("resultContract: resultContract!", generated);
    }

    [Fact]
    public void Generator_RejectsNestedCancellationFinalizerDeclaration()
    {
        var compilation = CreateCompilation(CancellationFinalizerSource("""
            if (input.Length > 0)
            {
                process.OnCancellation(Protocol);
            }
            """));
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("root computation body", diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_RejectsDuplicateCancellationFinalizerDeclarations()
    {
        var compilation = CreateCompilation(CancellationFinalizerSource("""
            process.OnCancellation(Protocol, id: new("cancel/first"));
            process.OnCancellation(Protocol, id: new("cancel/second"));
            """));
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("only one cancellation finalizer", diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_RejectsCancellationFinalizerForDifferentRootInput()
    {
        var source = CancellationFinalizerSource(
            "process.OnCancellation(WrongProtocol);",
            """
            private static ProcessInvocationProtocol<ProcessCancellationFinalizationInput<int>, ProcessCancellationAcknowledgement> WrongProtocol => null!;
            """);
        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("exact root Process input type", diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_ReportsUnsupportedPureComputationAtItsSource()
    {
        var source = """
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             var value = input.ToUpperInvariant();
                             return value;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC004");

        Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("ToUpperInvariant", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("return process.Unreachable<string>();")]
    [InlineData("if (input) return process.Unreachable<string>(); return \"ok\";")]
    [InlineData("if (input) { if (!input) { return process.Unreachable<string>(); } } return \"ok\";")]
    [InlineData("if (input) return \"ok\"; return process.Unreachable<string>();")]
    [InlineData("switch (input) { case true: return \"ok\"; default: break; } return process.Unreachable<string>();")]
    public void Reachable_marker_is_rejected_at_the_return(string body)
    {
        var source = $$"""
            using Cohesive.Processes.Authoring;
            namespace Sample;
            [GenerateProcessDefinition(nameof(Run))]
            public static partial class Example
            {
                private static async ProcessTask<string> Run(ProcessContext process, bool input)
                {
                    {{body}}
                }
            }
            """;
        var run = RunGenerator(CreateCompilation(source), out _);
        var diagnostic = Assert.Single(run.Results.SelectMany(x => x.Diagnostics));
        Assert.Equal("COHPC003", diagnostic.Id);
        Assert.Contains("path can reach process.Unreachable", diagnostic.GetMessage());
        Assert.Equal("return process.Unreachable<string>();",
            diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
        Assert.Empty(run.Results.SelectMany(x => x.GeneratedSources));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Enum_switch_requires_every_declared_outcome(bool complete)
    {
        var source = """
            using Cohesive.Processes.Authoring;
            namespace Sample;
            public enum Outcome { Accepted, Rejected }
            [GenerateProcessDefinition(nameof(Run))]
            public static partial class Example
            {
                private static async ProcessTask<string> Run(ProcessContext process, Outcome input)
                {
                    switch (input)
                    {
                        case Outcome.Accepted: return "ok";
                        REJECTION
                    }
                    return process.Unreachable<string>();
                }
            }
            """.Replace("REJECTION", complete ? "case Outcome.Rejected: return \"no\";" : "");
        var run = RunGenerator(CreateCompilation(source), out var output);
        if (complete)
        {
            Assert.Empty(run.Results.SelectMany(x => x.Diagnostics));
            Assert.DoesNotContain(output.GetDiagnostics(), x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            Assert.Contains("BranchCompleteness.Exhaustive", Assert.Single(run.Results.SelectMany(x => x.GeneratedSources)).SourceText.ToString());
        }
        else Assert.Contains(run.Results.SelectMany(x => x.Diagnostics), x => x.GetMessage().Contains("every declared outcome"));
    }

    [Theory]
    [InlineData("Outcome", "bool", "return input == (Outcome)VALUE;")]
    [InlineData("Outcome?", "bool", "return input == (Outcome)VALUE;")]
    [InlineData("Outcome?", "bool", "return input == (Outcome?)VALUE;")]
    [InlineData("Outcome?", "bool", "return input == ((Outcome)VALUE);")]
    [InlineData("Outcome", "bool", "return (Outcome)(VALUE + 0) == input;")]
    [InlineData("Outcome", "bool", "var r = (Outcome)VALUE; return input == r;")]
    [InlineData("Outcome", "bool", "const Outcome r = (Outcome)VALUE; return input == r;")]
    [InlineData("Outcome?", "bool", "Outcome? r = (Outcome)VALUE; return input == r;")]
    [InlineData("Outcome?", "bool", "var r = (Outcome?)VALUE; return input == r;")]
    [InlineData("Outcome?", "bool", "var a = (Outcome)VALUE; Outcome? b = a; return input == b;")]
    [InlineData("Outcome", "Outcome", "var r = (Outcome)VALUE; return r;")]
    [InlineData("Outcome", "Outcome?", "Outcome? r = (Outcome)VALUE; return r;")]
    public void EnumOutcome_CastRequiresADeclaredValue(string input, string result, string body)
    {
        var valid = EnumProcess(input, result, body.Replace("VALUE", "1"));
        Assert.Empty(valid.Diagnostics);
        Assert.Contains("GetWireName(", Assert.Single(valid.GeneratedSources).SourceText.ToString());

        var invalid = EnumProcess(input, result, body.Replace("VALUE", "42"));
        Assert.Contains(invalid.Diagnostics, x => x.GetMessage().Contains("enum constant has no stable declared name"));
        Assert.Empty(invalid.GeneratedSources);
    }

    [Theory]
    [InlineData("Accepted, Rejected, AlsoRejected = Rejected", "duplicate enum value")]
    [InlineData("Accepted, Rejected, [JsonStringEnumMemberName(\"Rejected\")] Other", "duplicate enum wire name")]
    public void EnumOutcome_AmbiguousCatalogFailsBeforeExecution(string members, string reason)
    {
        // Referencing even an unrelated member would initialize the whole invalid catalog.
        var run = EnumProcess("Outcome", "bool", "return input == Outcome.Accepted;", members);
        Assert.Contains(run.Diagnostics, diagnostic => diagnostic.GetMessage().Contains(reason));
        Assert.Empty(run.GeneratedSources);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter))]", false)]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter<Outcome>))]", false)]
    public void EnumOutcome_MemberNamesRequireAStringConverter(string attribute, bool valid)
    {
        var run = EnumProcess("Outcome", "bool", "return input == Outcome.Rejected;",
            "Accepted, [JsonStringEnumMemberName(\"Accepted\")] Rejected", attribute);
        if (valid)
        {
            Assert.Empty(run.Diagnostics);
            Assert.Contains("GetWireName(", Assert.Single(run.GeneratedSources).SourceText.ToString());
        }
        else
        {
            Assert.Contains(run.Diagnostics, diagnostic => diagnostic.GetMessage().Contains("duplicate enum wire name"));
            Assert.Empty(run.GeneratedSources);
        }
    }

    [Fact]
    public void EnumOutcome_NumericConstantConversionRemainsNumeric()
    {
        var run = EnumProcess("int", "bool", "return input == (int)(Outcome)1;");
        Assert.Empty(run.Diagnostics);
        var source = Assert.Single(run.GeneratedSources).SourceText.ToString();
        Assert.Contains("Expr.Const(1)", source);
        Assert.DoesNotContain("GetWireName(", source);
    }

    [Fact]
    public void EnumOutcome_CustomConverterHasNoStaticCatalog()
    {
        var run = EnumProcess("Outcome", "bool", "return input == Outcome.Rejected;",
            attribute: "sealed class Custom : JsonStringEnumConverter { } [JsonConverter(typeof(Custom))]");
        Assert.Contains(run.Diagnostics, diagnostic => diagnostic.GetMessage().Contains("unsupported enum converter"));
        Assert.Empty(run.GeneratedSources);
    }

    static GeneratorRunResult EnumProcess(string input, string result, string body, string members = "Accepted, Rejected",
        string attribute = "[JsonConverter(typeof(JsonStringEnumConverter<Outcome>))]")
    {
        var source = $$"""
            using Cohesive.Processes.Authoring;
            using System.Text.Json.Serialization;
            namespace Sample;
            {{attribute}}
            public enum Outcome { {{members}} }
            [GenerateProcessDefinition(nameof(Run))]
            public static partial class Example
            {
                private static async ProcessTask<{{result}}> Run(ProcessContext process, {{input}} input)
                {
                    {{body}}
                }
            }
            """;
        var run = RunGenerator(CreateCompilation(source), out var output);
        Assert.DoesNotContain(output.GetDiagnostics(), x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        return Assert.Single(run.Results);
    }

    [Fact]
    public void Generator_LowersExactSwitchToCanonicalMatch()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class StatusProcess
                     {
                         private static ExecutionDefinitionReference StatusQuery => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             var status = await process.Query<string>(StatusQuery, input, id: new("status-query"));
                             switch (status)
                             {
                                 case "ready":
                                     return "accepted";
                                 case "blocked":
                                     return "rejected";
                                 default:
                                     return "pending";
                             }
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.Match", generated);
        Assert.Contains("new(\"status-query\")", generated);
        Assert.Contains("pattern: \"ready\"", generated);
        Assert.Contains("pattern: \"blocked\"", generated);
        Assert.Contains("BranchCompleteness.Fallback", generated);
    }

    [Fact]
    public void Generator_LowersExplicitChoiceAndMatchPoliciesWithoutCallbacks()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ExplicitDecisionProcess
                     {
                         private static ExecutionDefinitionReference StatusQuery => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, DecisionInput input)
                         {
                             async ProcessTask Escalate()
                             {
                                 await process.Timer(input.DueAt);
                             }

                             async ProcessTask Continue()
                             {
                                 await process.Timer(input.DueAt);
                             }

                             async ProcessTask Otherwise()
                             {
                                 await process.Timer(input.DueAt);
                             }

                             var status = await process.Query<string>(StatusQuery, input.Status, id: new("status"));
                             await process.Choice(
                                 selection: CaseSelection.OrderedFirstMatch,
                                 completeness: BranchCompleteness.Fallback,
                                 cases:
                                 [
                                     process.When(status == "blocked", Escalate, id: new("choice/blocked")),
                                     process.When(status == "ready", Continue)
                                 ],
                                 fallback: Otherwise,
                                 id: new("status-choice"));
                             await process.Match(
                                 value: status,
                                 selection: CaseSelection.OrderedFirstMatch,
                                 completeness: BranchCompleteness.Fallback,
                                 cases:
                                 [
                                     process.Case("blocked", Escalate, id: new("match/blocked")),
                                     process.Case("ready", Continue)
                                 ],
                                 fallback: Otherwise,
                                 id: new("status-match"));
                             return status;
                         }
                     }

                     public sealed record DecisionInput(string Status, DateTimeOffset DueAt);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.Choice(id:", generated);
        Assert.Contains("new(\"status-choice\")", generated);
        Assert.Contains("selection: (CaseSelection.OrderedFirstMatch)", generated);
        Assert.Contains("completeness: (BranchCompleteness.Fallback)", generated);
        Assert.Contains("__builder.Match(id:", generated);
        Assert.Contains("new(\"status-match\")", generated);
        Assert.Contains("matchedValue:", generated);
        Assert.Contains("pattern: (\"blocked\")", generated);
        Assert.Contains("new(\"choice/blocked\")", generated);
        Assert.Contains("new(\"match/blocked\")", generated);
        Assert.DoesNotContain("ProcessChoiceArm", generated);
        Assert.DoesNotContain("ProcessMatchArm", generated);
        Assert.DoesNotContain("ProcessBranch", generated);
        Assert.DoesNotContain("System.Func", generated);
    }

    [Theory]
    [InlineData("BranchCompleteness.Fallback", "null", "fallback completeness requires a named fallback branch")]
    [InlineData("BranchCompleteness.Exhaustive", "Otherwise", "exhaustive completeness cannot declare a fallback branch")]
    public void Generator_RejectsChoicePolicyAndFallbackMismatch(
        string completeness,
        string fallback,
        string expected)
    {
        var source = $$"""
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidChoiceProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Selected()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch);
                             }
                             async ProcessTask Otherwise()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch);
                             }
                             await process.Choice(
                                 selection: CaseSelection.OrderedFirstMatch,
                                 completeness: {{completeness}},
                                 cases: [process.When(input == "selected", Selected)],
                                 fallback: {{fallback}});
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains(expected, diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("CaseSelection.Unspecified", "BranchCompleteness.Fallback")]
    [InlineData("CaseSelection.OrderedFirstMatch", "BranchCompleteness.Unspecified")]
    public void Generator_RejectsUnspecifiedExplicitDecisionPolicies(
        string selection,
        string completeness)
    {
        var source = $$"""
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidPolicyProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Selected()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch);
                             }
                             async ProcessTask Otherwise()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch);
                             }
                             await process.Choice(
                                 selection: {{selection}},
                                 completeness: {{completeness}},
                                 cases: [process.When(input == "selected", Selected)],
                                 fallback: Otherwise);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("cannot be Unspecified", diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_ReportsDuplicateExactIdentityAtTheSecondDeclaration()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class DuplicateIdentityProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask First()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch, id: new("timer/first"));
                             }
                             async ProcessTask Second()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch, id: new("timer/second"));
                             }
                             await process.Choice(
                                 selection: CaseSelection.OrderedFirstMatch,
                                 completeness: BranchCompleteness.Exhaustive,
                                 cases:
                                 [
                                     process.When(input == "first", First, id: new("case/duplicate")),
                                     process.When(input != "first", Second, id: new("case/duplicate"))
                                 ]);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC007");

        Assert.Contains("case/duplicate", diagnostic.GetMessage());
        Assert.Equal(26, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsRuntimeDerivedExactMatchPattern()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class RuntimePatternProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, PatternInput input)
                         {
                             async ProcessTask Selected()
                             {
                                 await process.Timer(input.DueAt);
                             }
                             await process.Match(
                                 value: input.Value,
                                 selection: CaseSelection.OrderedFirstMatch,
                                 completeness: BranchCompleteness.Exhaustive,
                                 cases: [process.Case(input.Value, Selected)]);
                             return input.Value;
                         }
                     }

                     public sealed record PatternInput(string Value, DateTimeOffset DueAt);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("cannot depend on runtime bindings", diagnostic.GetMessage());
        Assert.Equal(20, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_LowersLocalFunctionBranchesToCanonicalForkAndJoin()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ParallelNotificationProcess
                     {
                         private static RequestContractReference SendEmail => null!;
                         private static RequestContractReference RecordAudit => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Notify()
                             {
                                 var delivery = await process.Effect<string>(SendEmail, Completed, input);
                             }

                             async ProcessTask Audit()
                             {
                                 var receipt = await process.Effect<string>(RecordAudit, Completed, input);
                             }

                             await process.ForkJoin(new ExecutionNodeId("notifications"), Notify(), Audit());
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.Fork", generated);
        Assert.Contains("__builder.Join", generated);
        Assert.Equal(2, Count(generated, "__builder.Request(id:"));
        Assert.Contains("ProcessJoinMode.All", generated);
        Assert.Contains("ProcessJoinFailurePolicy.FailFast", generated);
        Assert.Contains("new ExecutionNodeId(\"notifications\")", generated);
        Assert.DoesNotContain("Notify()", generated);
        Assert.DoesNotContain("Audit()", generated);
        Assert.DoesNotContain("ProcessTaskMethodBuilder", generated);
    }

    [Fact]
    public void Generator_LowersTypedForkResultsAndAdmissionWithoutPersistingTupleSyntax()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ParallelReceiptProcess
                     {
                         private static RequestContractReference RecordAudit => null!;
                         private static RequestContractReference NotifyOwner => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<Receipt> Audit()
                             {
                                 var receipt = await process.Effect<Receipt>(RecordAudit, Completed, input);
                                 return new Receipt("audit-" + receipt.Id);
                             }

                             async ProcessTask<Receipt> Notify()
                             {
                                 var receipt = await process.Effect<Receipt>(NotifyOwner, Completed, input);
                                 return new Receipt("notify-" + receipt.Id);
                             }

                             var (auditReceipt, notifyReceipt) = await process.ForkJoin(
                                 process.Branch(Audit(), capacityDomain: "outbound"),
                                 Notify(),
                                 admission: ProcessAdmission.Bounded(
                                     maximumParallelism: 1,
                                     maximumStartsPerActivation: 1,
                                     capacityDomains: [ProcessCapacity.Domain("outbound", maximumParallelism: 1)]),
                                 id: new("parallel-receipts"));
                             return auditReceipt.Id + notifyReceipt.Id;
                         }
                     }

                     public sealed record Receipt(string Id);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("new global::Cohesive.Processes.IR.ProcessWorkLimits", generated);
        Assert.Contains("ProcessCapacity.Domain(\"outbound\", maximumParallelism: 1)", generated);
        Assert.Contains("capacityDomain: (\"outbound\")", generated);
        Assert.Contains("new(\"parallel-receipts\")", generated);
        Assert.Equal(2, Count(generated, "FieldPathSegment.ForField(\"Id\")"));
        Assert.DoesNotContain("ValueTuple", generated);
        Assert.DoesNotContain("auditReceipt", generated);
        Assert.DoesNotContain("notifyReceipt", generated);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Generator_LowersEverySupportedTypedForkArity(int arity)
    {
        var source = TypedForkSource(arity);

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(arity, Count(generated, "__builder.Request(id:"));
        Assert.Contains($"__fork_branch_{arity - 1}_", generated);
        Assert.DoesNotContain("ValueTuple", generated);
    }

    [Fact]
    public void Generator_ReportsTypedForkBranchWithoutOneFinalResultExpression()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidTypedForkProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<string> ConditionalBranch()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 if (input == "special")
                                     return value;
                                 return value;
                             }

                             async ProcessTask<string> FinalBranch()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value;
                             }

                             var (first, second) = await process.ForkJoin(ConditionalBranch(), FinalBranch());
                             return first + second;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("has ambiguous result paths", diagnostic.GetMessage());
        Assert.Equal(14, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_ReportsMissingTypedForkBranchResult()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class MissingBranchResultProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<string> Missing()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                             }

                             async ProcessTask<string> Complete()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value;
                             }

                             var results = await process.ForkJoin(Missing(), Complete());
                             return results.Item2;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("has no portable result expression", diagnostic.GetMessage());
        Assert.Equal("/samples/ApproveCustomerProcess.cs", diagnostic.Location.SourceTree?.FilePath);
    }

    [Fact]
    public void Generator_ReportsPathPartialTypedForkBranchResult()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class PartialBranchResultProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<string> Partial()
                             {
                                 var first = await process.Effect<string>(Request, Completed, input);
                                 if (input == "return")
                                     return first;
                                 var second = await process.Effect<string>(Request, Completed, input);
                             }

                             async ProcessTask<string> Complete()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value;
                             }

                             var results = await process.ForkJoin(Partial(), Complete());
                             return results.Item2;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("has a path-partial result", diagnostic.GetMessage());
        Assert.Equal(18, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_ReportsRuntimeDependentForkCapacityAtTheAnnotation()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidCapacityProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<string> First()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value;
                             }

                             async ProcessTask<string> Second()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value;
                             }

                             var (first, second) = await process.ForkJoin(
                                 process.Branch(First(), capacityDomain: input),
                                 Second(),
                                 admission: ProcessAdmission.Bounded(
                                     maximumParallelism: 1,
                                     capacityDomains: [ProcessCapacity.Domain("fixed", maximumParallelism: 1)]));
                             return first + second;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("capacity domains", diagnostic.GetMessage());
        Assert.Equal(27, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_ReportsUnusedNonPortableTypedBranchResult()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidBranchResultProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<string> First()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value.ToUpperInvariant();
                             }

                             async ProcessTask<string> Second()
                             {
                                 var value = await process.Effect<string>(Request, Completed, input);
                                 return value;
                             }

                             var ignored = await process.ForkJoin(First(), Second());
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC004");

        Assert.Contains("branch 'First' result is not portable", diagnostic.GetMessage());
        Assert.Contains("ToUpperInvariant", diagnostic.GetMessage());
        Assert.Equal(17, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_LowersDurableTimerRequestAndAwaitMatchWithoutCallbacks()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class DurableWaitProcess
                     {
                         private static RequestContractReference Outbound => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");
                         private static SignalContractReference Signal => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             await process.Timer(input.DueAt);

                             async ProcessTask CompletedBranch(string value) { }
                             await process.Effect(
                                 Outbound,
                                 input.Value,
                                 [process.Outcome<string>(Completed, CompletedBranch)]);

                             async ProcessTask Signalled(string value) { }
                             async ProcessTask TimedOut() { }
                             await process.AwaitMatch(
                                 clauses:
                                 [
                                     process.Signal<string>(Signal, Signalled, priority: 10, when: value => value == input.Value),
                                     process.Deadline(input.DueAt, TimedOut)
                                 ],
                                 arbitration: ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                                 lateInput: ProcessAwaitInputDisposition.Observe,
                                 staleInput: ProcessAwaitInputDisposition.Reject,
                                 duplicateInput: ProcessAwaitInputDisposition.ReusePriorDisposition,
                                 missingTarget: ProcessAwaitMissingTargetDisposition.DeadLetter,
                                 retentionHorizon: TimeSpan.FromDays(7));
                             return input.Value;
                         }
                     }

                     public sealed record Input(DateTimeOffset DueAt, string Value);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.Timer", generated);
        Assert.Contains("__builder.Request", generated);
        Assert.Contains("__builder.AwaitMatch", generated);
        Assert.Contains("__builder.AwaitInteractionClause", generated);
        Assert.Contains("__builder.AwaitTimerClause", generated);
        Assert.DoesNotContain("CompletedBranch(", generated);
        Assert.DoesNotContain("Signalled(", generated);
        Assert.DoesNotContain("TimedOut(", generated);
        Assert.DoesNotContain("System.Func", generated);
        Assert.DoesNotContain("callback", generated, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generator_FusesTypedAwaitMatchSwitchIntoCanonicalClauseContinuations()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     public abstract record ReviewOutcome;
                     public sealed record ReviewSubmitted(string Decision) : ReviewOutcome;
                     public sealed record ReviewTimedOut : ReviewOutcome;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ReviewProcess
                     {
                         private static SignalContractReference Submitted => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             var review = await process.AwaitMatch<ReviewOutcome>(
                                 clauses:
                                 [
                                     process.Signal<ReviewSubmitted>(Submitted, priority: 10),
                                     process.Deadline<ReviewTimedOut>(input.DueAt)
                                 ],
                                 arbitration: ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                                 lateInput: ProcessAwaitInputDisposition.Observe,
                                 staleInput: ProcessAwaitInputDisposition.Reject,
                                 duplicateInput: ProcessAwaitInputDisposition.ReusePriorDisposition,
                                 missingTarget: ProcessAwaitMissingTargetDisposition.DeadLetter,
                                 retentionHorizon: TimeSpan.FromDays(7));
                             switch (review)
                             {
                                 case ReviewSubmitted { Decision: var decision }:
                                     return decision;
                                 case ReviewTimedOut _:
                                     return input.Fallback;
                             }
                             return process.Unreachable<string>();
                         }
                     }

                     public sealed record Input(DateTimeOffset DueAt, string Fallback);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.AwaitMatch", generated);
        Assert.Contains("__builder.AwaitInteractionClause", generated);
        Assert.Contains("__builder.AwaitTimerClause", generated);
        Assert.Contains("__builder.Output<global::Sample.ReviewSubmitted>", generated);
        Assert.DoesNotContain("ReviewOutcome", generated);
        Assert.DoesNotContain("ValueTuple", generated);
        Assert.DoesNotContain("callback", generated, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generator_RejectsNonExhaustiveTypedAwaitMatchAtTheSwitch()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     public abstract record ReviewOutcome;
                     public sealed record ReviewSubmitted(string Decision) : ReviewOutcome;
                     public sealed record ReviewTimedOut : ReviewOutcome;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ReviewProcess
                     {
                         private static SignalContractReference Submitted => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             var review = await process.AwaitMatch<ReviewOutcome>(
                                 clauses:
                                 [
                                     process.Signal<ReviewSubmitted>(Submitted),
                                     process.Deadline<ReviewTimedOut>(input.DueAt)
                                 ],
                                 arbitration: ProcessAwaitArbitration.ExclusivePriorityThenClauseId,
                                 lateInput: ProcessAwaitInputDisposition.Observe,
                                 staleInput: ProcessAwaitInputDisposition.Reject,
                                 duplicateInput: ProcessAwaitInputDisposition.ReusePriorDisposition,
                                 missingTarget: ProcessAwaitMissingTargetDisposition.DeadLetter,
                                 retentionHorizon: TimeSpan.FromDays(7));
                             switch (review)
                             {
                                 case ReviewSubmitted submitted:
                                     return submitted.Decision;
                             }
                             return input.Fallback;
                         }
                     }

                     public sealed record Input(DateTimeOffset DueAt, string Fallback);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("typed AwaitMatch switch is not exhaustive", diagnostic.GetMessage());
        Assert.Contains("ReviewTimedOut", diagnostic.GetMessage());
        Assert.Equal(31, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_FusesTypedEffectSwitchIntoCanonicalRequestOutcomes()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     public sealed record Submission(string DatasetId);
                     public sealed record AcceptedPayload(string SubmissionId);
                     public sealed record FailurePayload(string Reason);
                     public abstract record SubmissionOutcome;
                     public sealed record Accepted(AcceptedPayload Payload) : SubmissionOutcome;
                     public sealed record Rejected(FailurePayload Payload) : SubmissionOutcome;
                     public sealed record SubmissionCases(
                         RequestProtocolCase<Accepted, AcceptedPayload> Accepted,
                         RequestProtocolCase<Rejected, FailurePayload> Rejected);

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class SubmissionProcess
                     {
                         private static RequestProtocol<Submission, SubmissionOutcome, SubmissionCases> Protocol => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Submission input)
                         {
                             var outcome = await process.Effect(Protocol, input);
                             switch (outcome)
                             {
                                 case Accepted(var accepted):
                                     return accepted.SubmissionId;
                                 case Rejected(var failure):
                                     return failure.Reason;
                             }
                             return process.Unreachable<string>();
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.Request", generated);
        Assert.Contains("CaseFor<global::Sample.Accepted>().Id", generated);
        Assert.Contains("CaseFor<global::Sample.Rejected>().Id", generated);
        Assert.Contains("Output<global::Sample.AcceptedPayload>", generated);
        Assert.Contains("Output<global::Sample.FailurePayload>", generated);
        Assert.Contains("NodeForRequestOutcome", generated);
        Assert.DoesNotContain("SubmissionOutcome", generated);
        Assert.DoesNotContain("callback", generated, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generator_RejectsNonExhaustiveTypedEffectAtTheSwitch()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     public sealed record Submission(string DatasetId);
                     public sealed record AcceptedPayload(string SubmissionId);
                     public sealed record FailurePayload(string Reason);
                     public abstract record SubmissionOutcome;
                     public sealed record Accepted(AcceptedPayload Payload) : SubmissionOutcome;
                     public sealed record Rejected(FailurePayload Payload) : SubmissionOutcome;
                     public sealed record SubmissionCases(
                         RequestProtocolCase<Accepted, AcceptedPayload> Accepted,
                         RequestProtocolCase<Rejected, FailurePayload> Rejected);

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class SubmissionProcess
                     {
                         private static RequestProtocol<Submission, SubmissionOutcome, SubmissionCases> Protocol => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Submission input)
                         {
                             var outcome = await process.Effect(Protocol, input);
                             switch (outcome)
                             {
                                 case Accepted(var accepted):
                                     return accepted.SubmissionId;
                             }
                             return process.Unreachable<string>();
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("typed Effect switch is not exhaustive", diagnostic.GetMessage());
        Assert.Contains("Rejected", diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_RejectsDuplicateTypedEffectCaseAtTheSecondCase()
    {
        var compilation = CreateCompilation(TypedEffectSource("""
            case Accepted(var accepted):
                return accepted.SubmissionId;
            case Accepted(var duplicate):
                return duplicate.SubmissionId;
            case Rejected(var failure):
                return failure.Reason;
            """));
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("Accepted", diagnostic.GetMessage());
        Assert.Contains("handled more than once", diagnostic.GetMessage());
        Assert.Contains("case Accepted(var duplicate)", diagnostic.Location.SourceTree!.GetText()
            .GetSubText(diagnostic.Location.SourceSpan).ToString());
    }

    [Fact]
    public void Generator_RejectsDefaultFallbackOnOtherwiseExhaustiveTypedEffect()
    {
        var compilation = CreateCompilation(TypedEffectSource("""
            case Accepted(var accepted):
                return accepted.SubmissionId;
            case Rejected(var failure):
                return failure.Reason;
            default:
                return input.DatasetId;
            """));
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("unguarded type case", diagnostic.GetMessage());
        Assert.Contains("default", diagnostic.Location.SourceTree!.GetText()
            .GetSubText(diagnostic.Location.SourceSpan).ToString());
    }

    [Fact]
    public void Generator_RejectsCallbackLambdaForDurableOutcomeAtItsSource()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class CallbackProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             await process.Effect(
                                 Request,
                                 input,
                                 [process.Outcome<string>(Completed, async value => { })]);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("must name a unique local async ProcessTask function", diagnostic.GetMessage());
        Assert.Equal(17, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsPartialJoinTupleDeconstructionAtItsSource()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class PartialJoinProcess
                     {
                         private static ExecutionDefinitionReference Query => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask<string> First()
                             {
                                 var value = await process.Query<string>(Query, input);
                                 return value;
                             }
                             async ProcessTask<string> Second()
                             {
                                 var value = await process.Query<string>(Query, input);
                                 return value;
                             }
                             var (first, second) = await process.ForkAny(
                                 branches: [First(), Second()],
                                 policy: ProcessJoin.Any(ProcessJoinCancellationPolicy.CancelRemaining));
                             return first + second;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("cannot be deconstructed", diagnostic.GetMessage());
        Assert.Equal(24, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsHostTaskRaceAtItsSource()
    {
        var source = """
                     using System.Threading.Tasks;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class HostRaceProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             await Task.WhenAny(Task.CompletedTask, Task.CompletedTask);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("ProcessContext", diagnostic.GetMessage());
        Assert.Equal(11, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_LowersChildAndBoundedPartitionWithoutCallbacksOrEnumerationState()
    {
        var source = """
                     using System;
                     using System.Collections.Immutable;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ChildWorkProcess
                     {
                         private static ExecutionDefinitionReference Child => null!;
                         private static ExecutionDefinitionReference Observe => null!;
                         private static RequestContractReference Request => null!;
                         private static ProcessChildOutcomeMapping Mapping => new(
                             new("completed"), new("failed"), new("cancelled"), new("terminated"));

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             async ProcessTask Completed(string value)
                             {
                                 var observed = await process.Query<string>(Observe, value);
                             }
                             async ProcessTask Failed(string value) { }
                             async ProcessTask Cancelled(string value) { }
                             async ProcessTask Terminated(string value) { }
                             await process.InvokeProcess(
                                 process: Child,
                                 contract: Request,
                                 outcomeMapping: Mapping,
                                 input: input.Value,
                                 purpose: ProcessChildPurpose.Work,
                                 cancellation: ProcessChildCancellationPolicy.Propagate,
                                 outcomes:
                                 [
                                     process.Outcome<string>(Mapping.Completed, Completed),
                                     process.Outcome<string>(Mapping.Failed, Failed),
                                     process.Outcome<string>(Mapping.Cancelled, Cancelled),
                                     process.Outcome<string>(Mapping.Terminated, Terminated)
                                 ]);

                             async ProcessTask PartitionFailed() { }
                             await process.ForEachPartition<string, string>(
                                 partitions: input.Partitions,
                                 progressIdentity: partition => partition,
                                 process: Child,
                                 contract: Request,
                                 outcomeMapping: Mapping,
                                 childInput: partition => partition + ":" + input.Value,
                                 limits: new ProcessWorkLimits(
                                     maximumItems: 10,
                                     maximumStartsPerActivation: 2,
                                     maximumParallelism: 2),
                                 failure: ProcessPartitionFailurePolicy.FailFast,
                                 capacityIdentity: partition => "target/a",
                                 capacityDomains: [new("target/a", maximumParallelism: 1)],
                                 cancellation: ProcessChildCancellationPolicy.Propagate,
                                 failed: PartitionFailed);
                             return input.Value;
                         }
                     }

                     public sealed record Input(string[] Partitions, string Value);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.InvokeProcess", generated);
        Assert.Contains("__builder.ForEachPartition", generated);
        Assert.Contains("maximumStartsPerActivation: 2", generated);
        Assert.Contains("role: \"partition\"", generated);
        Assert.DoesNotContain("Completed(", generated);
        Assert.DoesNotContain("PartitionFailed(", generated);
        Assert.DoesNotContain("System.Func", generated);
        Assert.DoesNotContain("IEnumerable", generated);
    }

    [Fact]
    public void Generator_LowersTypedChildProtocolAndSemanticHandlersToExistingCanonicalNode()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.Execution;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedChildProcess
                     {
                         private static ProcessInvocationProtocol<string, Result> Protocol => null!;

                         private static async ProcessTask<Result> Run(ProcessContext process, string input)
                         {
                             await process.InvokeProcess(
                                 protocol: Protocol,
                                 input: input,
                                 purpose: ProcessChildPurpose.Work,
                                 cancellation: ProcessChildCancellationPolicy.Propagate,
                                 completed: Completed,
                                 failed: Failed,
                                 cancelled: Cancelled,
                                 terminated: Terminated,
                                 id: new("invoke-child"));
                             return new Result(input);

                             async ProcessTask Completed(Result result) { }
                             async ProcessTask Failed(ProcessChildFailure failure) { }
                             async ProcessTask Cancelled() { }
                             async ProcessTask Terminated() { }
                         }
                     }

                     public sealed record Result(string Value);
                     """;

        var compilation = CreateCompilation(source);
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();
        Assert.Contains("__builder.InvokeProcess", generated);
        Assert.Equal(1, Count(generated, "var __protocol_"));
        Assert.Equal(1, Count(generated, "(Protocol)"));
        Assert.Contains(".Process.Reference", generated);
        Assert.Contains(".Request", generated);
        Assert.Contains(".OutcomeMapping.Completed", generated);
        Assert.Contains(".OutcomeMapping.Terminated", generated);
        Assert.DoesNotContain("Completed(", generated);
    }

    [Fact]
    public void Generator_LowersSharedTypedChildHandlersPerInvocationOccurrence()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.Execution;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class SharedTypedChildHandlersProcess
                     {
                         private static ProcessInvocationProtocol<string, Result> Protocol => null!;

                         private static async ProcessTask<Result> Run(ProcessContext process, Input input)
                         {
                             if (input.UseFirst)
                             {
                                 await process.InvokeProcess(
                                     protocol: Protocol,
                                     input: input.Value,
                                     purpose: ProcessChildPurpose.Reconciliation,
                                     cancellation: ProcessChildCancellationPolicy.Propagate,
                                     completed: Completed,
                                     failed: Failed,
                                     cancelled: Cancelled,
                                     terminated: Terminated,
                                     id: new("invoke-first"));
                             }
                             else
                             {
                                 await process.InvokeProcess(
                                     protocol: Protocol,
                                     input: input.Value,
                                     purpose: ProcessChildPurpose.Reconciliation,
                                     cancellation: ProcessChildCancellationPolicy.Propagate,
                                     completed: Completed,
                                     failed: Failed,
                                     cancelled: Cancelled,
                                     terminated: Terminated,
                                     id: new("invoke-second"));
                             }

                             return process.Unreachable<Result>();

                             async ProcessTask Completed(Result result)
                             {
                                 var completed = result;
                                 await process.Succeed(completed);
                             }

                             async ProcessTask Failed(ProcessChildFailure failure)
                             {
                                 var rejected = new Result("failed");
                                 await process.Terminate(rejected);
                             }

                             async ProcessTask Cancelled()
                             {
                                 await process.Terminate(new Result("cancelled"));
                             }

                             async ProcessTask Terminated()
                             {
                                 await process.Terminate(new Result("terminated"));
                             }
                         }
                     }

                     public sealed record Input(string Value, bool UseFirst);
                     public sealed record Result(string Value);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Diagnostics);
        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(2, Count(generated, "__builder.InvokeProcess"));
        Assert.Equal(4, Count(generated, "__builder.Output<"));
        Assert.All(
            Enumerable.Range(0, 4),
            index => Assert.Contains($"output: __authored_output_{index}", generated));
        Assert.DoesNotContain("Completed(", generated);

        var replay = RunGenerator(CreateCompilation(source), out _);
        var replayed = Assert.Single(replay.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();
        Assert.Equal(generated, replayed);
    }

    [Fact]
    public void Generator_LowersSharedTypedChildHandlersAcrossExhaustiveEffectCases()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.Execution;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     public sealed record Submission(string DatasetId);
                     public sealed record AcceptedPayload(string Value);
                     public sealed record RejectedPayload(string Value);
                     public abstract record SubmissionOutcome;
                     public sealed record Accepted(AcceptedPayload Payload) : SubmissionOutcome;
                     public sealed record Rejected(RejectedPayload Payload) : SubmissionOutcome;
                     public sealed record SubmissionCases(
                         RequestProtocolCase<Accepted, AcceptedPayload> Accepted,
                         RequestProtocolCase<Rejected, RejectedPayload> Rejected);

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class SharedEffectChildHandlersProcess
                     {
                         private static RequestProtocol<Submission, SubmissionOutcome, SubmissionCases> Provider => null!;
                         private static ProcessInvocationProtocol<string, string> Child => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, Submission input)
                         {
                             var outcome = await process.Effect(Provider, input, id: new("provider"));
                             switch (outcome)
                             {
                                 case Accepted(var accepted):
                                     await process.InvokeProcess(
                                         protocol: Child,
                                         input: accepted.Value,
                                         purpose: ProcessChildPurpose.Reconciliation,
                                         cancellation: ProcessChildCancellationPolicy.Propagate,
                                         completed: Completed,
                                         failed: Failed,
                                         cancelled: Cancelled,
                                         terminated: Terminated,
                                         id: new("accepted-child"));
                                     break;

                                 case Rejected(var rejected):
                                     await process.InvokeProcess(
                                         protocol: Child,
                                         input: rejected.Value,
                                         purpose: ProcessChildPurpose.Reconciliation,
                                         cancellation: ProcessChildCancellationPolicy.Propagate,
                                         completed: Completed,
                                         failed: Failed,
                                         cancelled: Cancelled,
                                         terminated: Terminated,
                                         id: new("rejected-child"));
                                     break;
                             }

                             return process.Unreachable<string>();

                             async ProcessTask Completed(string result)
                             {
                                 var completed = result;
                                 await process.Succeed(completed);
                             }

                             async ProcessTask Failed(ProcessChildFailure failure)
                             {
                                 var rejected = "failed";
                                 await process.Terminate(rejected);
                             }

                             async ProcessTask Cancelled()
                             {
                                 await process.Terminate("cancelled");
                             }

                             async ProcessTask Terminated()
                             {
                                 await process.Terminate("terminated");
                             }
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Diagnostics);
        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(2, Count(generated, "__builder.InvokeProcess"));
        Assert.Equal(6, Count(generated, "__builder.Output<"));
        Assert.Contains("CaseFor<global::Sample.Accepted>().Id", generated);
        Assert.Contains("CaseFor<global::Sample.Rejected>().Id", generated);
    }

    [Fact]
    public void Generator_RejectsDuplicateTypedChildSemanticHandlers()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.Execution;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedChildProcess
                     {
                         private static ProcessInvocationProtocol<string, string> Protocol => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Completed(string result) { }
                             async ProcessTask Failed(ProcessChildFailure failure) { }
                             async ProcessTask Cancelled() { }
                             await process.InvokeProcess(
                                 Protocol,
                                 input,
                                 ProcessChildPurpose.Work,
                                 ProcessChildCancellationPolicy.Propagate,
                                 Completed,
                                 Failed,
                                 Cancelled,
                                 Cancelled);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("unique local", diagnostic.GetMessage());
    }

    [Fact]
    public void CSharpRejectsTypedChildProtocolInputMismatch()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedChildProcess
                     {
                         private static ProcessInvocationProtocol<Input, string> Protocol => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Branch(string result) { }
                             await process.InvokeProcess(
                                 Protocol,
                                 input,
                                 ProcessChildPurpose.Work,
                                 ProcessChildCancellationPolicy.Propagate,
                                 Branch,
                                 Branch,
                                 Branch,
                                 Branch);
                             return input;
                         }
                     }

                     public sealed record Input(string Value);
                     """;

        var compilation = CreateCompilation(source);
        RunGenerator(compilation, out var outputCompilation);

        Assert.Contains(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Id == "CS0411"
                || diagnostic.Id == "CS1503");
    }

    [Fact]
    public void Generator_LowersTypedRelationHandleToItsExactReference()
    {
        var source = """
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Relations.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedRelationProcess
                     {
                         private static Relation<Input, Result> Normalize => null!;

                         private static async ProcessTask<Result> Run(ProcessContext process, Input input)
                         {
                             var result = await process.Query(Normalize, input);
                             return result;
                         }
                     }

                     public sealed record Input(string Value);
                     public sealed record Result(string Value);
                     """;

        var compilation = CreateCompilation(source);
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Contains("__builder.EvaluateRelation", generated);
        Assert.Contains("(Normalize).Reference", generated);
    }

    [Fact]
    public void CSharpRejectsTypedRelationInputMismatch()
    {
        var source = """
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Relations.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedRelationProcess
                     {
                         private static Relation<ExpectedInput, Result> Normalize => null!;

                         private static async ProcessTask<Result> Run(ProcessContext process, ActualInput input)
                         {
                             var result = await process.Query(Normalize, input);
                             return result;
                         }
                     }

                     public sealed record ExpectedInput(string Value);
                     public sealed record ActualInput(string Value);
                     public sealed record Result(string Value);
                     """;

        var compilation = CreateCompilation(source);
        RunGenerator(compilation, out var outputCompilation);

        Assert.Contains(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Id == "CS0411"
                || diagnostic.Id == "CS1503");
    }

    [Fact]
    public void Generator_LowersTypedHostedQueryHandleToItsExactReference()
    {
        var source = """
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Relations.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedHostedQueryProcess
                     {
                         private static HostedQuery<Input, Result> Acquire => null!;

                         private static async ProcessTask<Result> Run(ProcessContext process, Input input)
                         {
                             var result = await process.Read(Acquire, input);
                             return result;
                         }
                     }

                     public sealed record Input(string Value);
                     public sealed record Result(string Value);
                     """;

        var compilation = CreateCompilation(source);
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Contains("__builder.EvaluateRelation", generated);
        Assert.Contains("(Acquire).Reference", generated);
    }

    [Fact]
    public void CSharpRejectsTypedHostedQueryInputMismatch()
    {
        var source = """
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Relations.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedHostedQueryProcess
                     {
                         private static HostedQuery<ExpectedInput, Result> Acquire => null!;

                         private static async ProcessTask<Result> Run(ProcessContext process, ActualInput input)
                         {
                             var result = await process.Read(Acquire, input);
                             return result;
                         }
                     }

                     public sealed record ExpectedInput(string Value);
                     public sealed record ActualInput(string Value);
                     public sealed record Result(string Value);
                     """;

        var compilation = CreateCompilation(source);
        RunGenerator(compilation, out var outputCompilation);

        Assert.Contains(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Id == "CS0411"
                || diagnostic.Id == "CS1503");
    }

    [Theory]
    [InlineData("", "input.Items", "await process.Transition(Take, line.Id, line);", "MaxForEachItems")]
    [InlineData(", MaxForEachItems = 17", "input.Items", "await process.Transition(Take, line.Id, line);", "MaxForEachItems")]
    [InlineData(", MaxForEachItems = 4", "input.Stream", "await process.Transition(Take, line.Id, line);", "input array")]
    [InlineData(", MaxForEachItems = 4", "input.Items", "break;", "Transition statements")]
    [InlineData(", MaxForEachItems = 4", "input.Items", "await process.Transition(Take, line.Id, line, onRejection: TransitionRejection.ReturnOutcome);", "Transition statements")]
    public void ForEachRequiresBoundedOrderedAtomicTransitions(string options, string collection, string action, string reason)
    {
        var source = $$"""
            using Cohesive.Processes.Authoring;
            using Cohesive.Processes.IR;
            using Cohesive.Transitions.Authoring;
            [Process("test/foreach", "1", AtomicIsolation = ProcessIsolation.ReadCommitted{{options}})]
            public sealed partial class Basket : ProcessModel<Request, bool>
            {
                static Transition<Item, Item, bool> Take => null!;
                protected override async ProcessTask<bool> Execute(ProcessContext process, Request input)
                {
                    foreach (var line in {{collection}}) { {{action}} }
                    return true;
                }
            }
            public sealed record Request(Item[] Items, System.Collections.Generic.IEnumerable<Item> Stream);
            public sealed record Item(string Id);
            """;
        var result = RunGenerator(CreateCompilation(source), out _);
        Assert.Contains(reason, Assert.Single(result.Diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("(TransitionRejection)99")]
    [InlineData("Mode")]
    public void RejectionPolicyMustBeKnownAtBuildTime(string policy)
    {
        var source = $$"""
            using Cohesive.Processes.Authoring;
            using Cohesive.Transitions.Authoring;
            using Cohesive.Processes.IR;

            [Process("test/decision", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
            public sealed partial class Decision : ProcessModel<string, bool>
            {
                static Transition<Item, string, bool> Approve => null!;
                static TransitionRejection Mode => TransitionRejection.Abort;
                protected override async ProcessTask<bool> Execute(ProcessContext process, string input)
                {
                    var approved = await process.Transition(Approve, input, input, onRejection: {{policy}});
                    return approved;
                }
            }
            public sealed record Item(string Id);
            """;
        var result = RunGenerator(CreateCompilation(source), out _);
        Assert.Contains("onRejection must be a constant", Assert.Single(result.Diagnostics).GetMessage());
    }

    [Fact]
    public void RequiredLocalPreservesNestedWirePathAndExplicitTypedRefusal()
    {
        var source = """
            using Cohesive.Processes.Authoring;
            using Cohesive.Transitions.Authoring;
            using Cohesive.Processes.IR;
            using System.Text.Json.Serialization;

            [Process("test/decision", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
            public sealed partial class Decision : ProcessModel<Request, bool>
            {
                static Transition<Item, bool, bool> Approve => null!;
                protected override async ProcessTask<bool> Execute(ProcessContext process, Request input)
                {
                    var policy = process.RequireValue(input.Policy);
                    var approved = await process.Transition(Approve, input.Id, policy.Rules.Paused,
                        onRejection: TransitionRejection.ReturnOutcome);
                    return approved;
                }
            }
            public sealed record Request(string Id, Policy? Policy);
            public sealed record Policy(Rules Rules);
            public sealed record Rules([property: JsonPropertyName("paused_flag")] bool Paused);
            public sealed record Item(string Id);
            """;
        var compilation = CreateCompilation(source).AddReferences(
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute).Assembly.Location));
        var result = RunGenerator(compilation, out var compiled);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(compiled.GetDiagnostics(), d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var code = Assert.Single(result.Results.SelectMany(r => r.GeneratedSources)).SourceText.ToString();
        Assert.Contains("ExprFunctionNames.SelectMember", code);
        Assert.Contains("ExprFunctionNames.RequireValue", code);
        Assert.Contains("ForField(\"Rules\")", code);
        Assert.Contains("ForField(\"paused_flag\")", code);
        Assert.Contains("returnRejection: true", code);
    }

    [Fact]
    public void BooleanTransitionResultDoesNotHaveAnOutcomeWrapper()
    {
        var source = """
            using Cohesive.Processes.Authoring;
            using Cohesive.Transitions.Authoring;
            using Cohesive.Processes.IR;

            [Process("test/decision", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
            public sealed partial class Decision : ProcessModel<string, bool>
            {
                static Transition<Item, string, bool> Approve => null!;
                protected override async ProcessTask<bool> Execute(ProcessContext process, string input)
                {
                    var approved = await process.TryTransition(Approve, input, input);
                    if (!approved.Outcome) return false;
                    return true;
                }
            }
            public sealed record Item(string Id);
            """;
        var result = RunGenerator(CreateCompilation(source), out _);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("COHPC004", error.Id);
        Assert.Contains("already a Boolean", error.GetMessage());
        Assert.Contains("without .Outcome", error.GetMessage());
    }

    [Fact]
    public void Generator_LowersTypedTransitionHandleToItsExactReference()
    {
        var source = """
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Transitions.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedTransitionProcess
                     {
                         private static Transition<ReviewEntity, TransitionInput, TransitionOutcome> Approve => null!;

                         private static async ProcessTask<TransitionOutcome> Run(ProcessContext process, TransitionInput input)
                         {
                             var outcome = await process.Transition(Approve, "review-1", input);
                             await process.Transition(Approve, "review-2", input);
                             return outcome;
                         }
                     }

                     public abstract class ReviewEntity : Entity
                     {
                     }
                     public sealed record TransitionInput(string Reason);
                     public sealed record TransitionOutcome(string Status);
                     """;

        var compilation = CreateCompilation(source);
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Equal(2, Count(generated, "__builder.InvokeTransition"));
        Assert.Equal(2, Count(generated, "(Approve).Reference"));
    }

    [Fact]
    public void CSharpRejectsTypedTransitionInputMismatch()
    {
        var source = """
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Transitions.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedTransitionProcess
                     {
                         private static Transition<ReviewEntity, ExpectedInput, TransitionOutcome> Approve => null!;

                         private static async ProcessTask<TransitionOutcome> Run(ProcessContext process, ActualInput input)
                         {
                             var outcome = await process.Transition(Approve, "review-1", input);
                             return outcome;
                         }
                     }

                     public abstract class ReviewEntity : Entity
                     {
                     }
                     public sealed record ExpectedInput(string Reason);
                     public sealed record ActualInput(string Reason);
                     public sealed record TransitionOutcome(string Status);
                     """;

        var compilation = CreateCompilation(source);
        RunGenerator(compilation, out var outputCompilation);

        Assert.Contains(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Id == "CS0411"
                || diagnostic.Id == "CS1503");
    }

    [Fact]
    public void CSharpRequiresEveryTypedChildSemanticHandler()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.Execution;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class TypedChildProcess
                     {
                         private static ProcessInvocationProtocol<string, string> Protocol => null!;

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Completed(string result) { }
                             async ProcessTask Failed(ProcessChildFailure failure) { }
                             async ProcessTask Cancelled() { }
                             await process.InvokeProcess(
                                 protocol: Protocol,
                                 input: input,
                                 purpose: ProcessChildPurpose.Work,
                                 cancellation: ProcessChildCancellationPolicy.Propagate,
                                 completed: Completed,
                                 failed: Failed,
                                 cancelled: Cancelled);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);

        Assert.Contains(
            compilation.GetDiagnostics(),
            static diagnostic => diagnostic.Id == "CS7036");
    }

    [Fact]
    public void Generator_RejectsPartitionProjectionMethodGroupAtItsSource()
    {
        var source = """
                     using System;
                     using System.Collections.Immutable;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ChildWorkProcess
                     {
                         private static ExecutionDefinitionReference Child => null!;
                         private static RequestContractReference Request => null!;
                         private static ProcessChildOutcomeMapping Mapping => new(
                             new("completed"), new("failed"), new("cancelled"), new("terminated"));
                         private static string Progress(string partition) => partition;

                         private static async ProcessTask<string> Run(ProcessContext process, string[] input)
                         {
                             async ProcessTask Failed() { }
                             await process.ForEachPartition<string, string>(
                                 partitions: input,
                                 progressIdentity: Progress,
                                 process: Child,
                                 contract: Request,
                                 outcomeMapping: Mapping,
                                 childInput: partition => partition,
                                 limits: new ProcessWorkLimits(10, 2, 2),
                                 failure: ProcessPartitionFailurePolicy.FailFast,
                                 capacityIdentity: null,
                                 capacityDomains: [],
                                 cancellation: ProcessChildCancellationPolicy.Propagate,
                                 failed: Failed);
                             return "done";
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("inline pure lambda", diagnostic.GetMessage());
        Assert.Equal(23, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsIncompleteChildTerminalMappingAtItsSource()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class ChildProcess
                     {
                         private static ExecutionDefinitionReference Child => null!;
                         private static RequestContractReference Request => null!;
                         private static ProcessChildOutcomeMapping Mapping => new(
                             new("completed"), new("failed"), new("cancelled"), new("terminated"));

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Completed(string value) { }
                             async ProcessTask Failed(string value) { }
                             async ProcessTask Cancelled(string value) { }
                             await process.InvokeProcess(
                                 Child,
                                 Request,
                                 Mapping,
                                 input,
                                 ProcessChildPurpose.Work,
                                 ProcessChildCancellationPolicy.Propagate,
                                 [
                                     process.Outcome<string>(Mapping.Completed, Completed),
                                     process.Outcome<string>(Mapping.Failed, Failed),
                                     process.Outcome<string>(Mapping.Cancelled, Cancelled)
                                 ]);
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("exactly one branch", diagnostic.GetMessage());
        Assert.Equal(20, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsRuntimeDerivedPartitionCapacityPolicyAtItsSource()
    {
        var source = """
                     using System.Collections.Immutable;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class PartitionProcess
                     {
                         private static ExecutionDefinitionReference Child => null!;
                         private static RequestContractReference Request => null!;
                         private static ProcessChildOutcomeMapping Mapping => new(
                             new("completed"), new("failed"), new("cancelled"), new("terminated"));

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             async ProcessTask Failed() { }
                             await process.ForEachPartition<string, string>(
                                 partitions: input.Partitions,
                                 progressIdentity: partition => partition,
                                 process: Child,
                                 contract: Request,
                                 outcomeMapping: Mapping,
                                 childInput: partition => partition,
                                 limits: new ProcessWorkLimits(10, 2, 2),
                                 failure: ProcessPartitionFailurePolicy.FailFast,
                                 capacityIdentity: partition => "target/a",
                                 capacityDomains: input.CapacityDomains,
                                 cancellation: ProcessChildCancellationPolicy.Propagate,
                                 failed: Failed);
                             return input.Value;
                         }
                     }

                     public sealed record Input(
                         string[] Partitions,
                         ImmutableArray<ProcessCapacityDomainLimit> CapacityDomains,
                         string Value);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("cannot depend on runtime bindings", diagnostic.GetMessage());
        Assert.Equal(29, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_LowersBoundedRecurrenceAndCompensationWithoutHostLoopState()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class PollingProcess
                     {
                         private static RequestContractReference PollRequest => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");
                         private static ExecutionDefinitionReference Compensation => null!;
                         private static RequestContractReference CompensationRequest => null!;
                         private static ProcessChildOutcomeMapping Mapping => new(
                             new("completed"), new("failed"), new("cancelled"), new("terminated"));

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             async ProcessTask<PollResult> Poll()
                             {
                                 await process.Timer(input.DueAt);
                                 var observation = await process.Effect<string>(PollRequest, Completed, input.Value);
                                 return new(observation, observation);
                             }
                             async ProcessTask Compensated(string value) { }
                             async ProcessTask CompensationFailed(string value) { }
                             async ProcessTask CompensationCancelled(string value) { }
                             async ProcessTask CompensationTerminated(string value) { }
                             async ProcessTask Exhausted()
                             {
                                 await process.InvokeProcess(
                                     process: Compensation,
                                     contract: CompensationRequest,
                                     outcomeMapping: Mapping,
                                     input: input.Value,
                                     purpose: ProcessChildPurpose.Compensation,
                                     cancellation: ProcessChildCancellationPolicy.Propagate,
                                     outcomes:
                                     [
                                         process.Outcome<string>(Mapping.Completed, Compensated),
                                         process.Outcome<string>(Mapping.Failed, CompensationFailed),
                                         process.Outcome<string>(Mapping.Cancelled, CompensationCancelled),
                                         process.Outcome<string>(Mapping.Terminated, CompensationTerminated)
                                     ]);
                             }
                             async ProcessTask Stalled() { }

                             var final = await process.RepeatAcrossActivation(
                                 occurrence: Poll(),
                                 continueWhen: observation => observation.Status == "pending",
                                 progress: observation => observation.Version,
                                 policy: new ProcessRecurrencePolicy(
                                     maximumOccurrences: 5,
                                     maximumUnchangedProgressOccurrences: 2),
                                 exhausted: Exhausted,
                                 stalled: Stalled);
                             return final.Status;
                         }
                     }

                     public sealed record Input(string Value, DateTimeOffset DueAt);
                     public sealed record PollResult(string Status, string Version);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.RepeatAcrossActivation", generated);
        Assert.Contains("__builder.Timer", generated);
        Assert.Contains("__builder.InvokeProcess", generated);
        Assert.Contains("ProcessChildPurpose.Compensation", generated);
        Assert.Contains("maximumOccurrences: 5", generated);
        Assert.Contains("role: \"repeat\"", generated);
        Assert.DoesNotContain("System.Func", generated);
        Assert.DoesNotContain("ProcessProjection", generated);
    }

    [Fact]
    public void Generator_JoinsTheSoleContinuingTypedEffectOutcomeIntoARecurrenceValue()
    {
        var compilation = CreateCompilation(TypedEffectRecurrenceSource(
            observedBody: """
                await process.Timer(input.DueAt);
                return observed;
                """,
            rejectedBody: """
                await process.Succeed(failure.Status);
                return process.Unreachable<Observation>();
                """,
            timedOutBody: """
                await process.Terminate(timeout.Status);
                return process.Unreachable<Observation>();
                """));

        var runResult = RunGenerator(compilation, out var outputCompilation);
        var generated = Assert.Single(runResult.Results.SelectMany(static result => result.GeneratedSources))
            .SourceText
            .ToString();

        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        Assert.Empty(runResult.Results.SelectMany(static result => result.Diagnostics));
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains("__builder.Request", generated);
        Assert.Contains("__builder.RepeatAcrossActivation", generated);
        Assert.Contains("__builder.Timer", generated);
        Assert.Contains("__builder.Return", generated);
        Assert.Contains("__builder.Fail", generated);
    }

    [Fact]
    public void Generator_RejectsAmbiguousTypedEffectRecurrenceJoinAtTheSecondResult()
    {
        var compilation = CreateCompilation(TypedEffectRecurrenceSource(
            observedBody: "return observed;",
            rejectedBody: "return failure;",
            timedOutBody: """
                await process.Terminate(timeout.Status);
                return process.Unreachable<Observation>();
                """));

        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        Assert.Contains("ambiguous portable result paths", diagnostic.GetMessage());
        Assert.Contains(
            "return failure;",
            diagnostic.Location.SourceTree!.GetText().GetSubText(diagnostic.Location.SourceSpan).ToString());
    }

    [Fact]
    public void Generator_RejectsResultlessTypedEffectOutcomeWithoutCrashing()
    {
        var compilation = CreateCompilation(TypedEffectRecurrenceSource(
            observedBody: "return observed;",
            rejectedBody: """
                await process.Timer(input.DueAt);
                return process.Unreachable<Observation>();
                """,
            timedOutBody: """
                await process.Terminate(timeout.Status);
                return process.Unreachable<Observation>();
                """));

        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        Assert.Contains("path can reach process.Unreachable", diagnostic.GetMessage());
        Assert.Contains(
            "return process.Unreachable<Observation>();",
            diagnostic.Location.SourceTree!.GetText().GetSubText(diagnostic.Location.SourceSpan).ToString());
    }

    [Fact]
    public void Generator_RejectsTypedEffectRecurrenceWithoutAContinuingResultPath()
    {
        var compilation = CreateCompilation(TypedEffectRecurrenceSource(
            observedBody: """
                await process.Succeed(observed.Status);
                return process.Unreachable<Observation>();
                """,
            rejectedBody: """
                await process.Succeed(failure.Status);
                return process.Unreachable<Observation>();
                """,
            timedOutBody: """
                await process.Terminate(timeout.Status);
                return process.Unreachable<Observation>();
                """));

        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        Assert.Contains("has no continuing portable result path", diagnostic.GetMessage());
    }

    [Fact]
    public void Generator_RejectsIncompatibleTypedEffectRecurrenceResultAtItsReturn()
    {
        var compilation = CreateCompilation(TypedEffectRecurrenceSource(
            observedBody: "return observed;",
            rejectedBody: """
                await process.Succeed(failure.Status);
                return process.Unreachable<object>();
                """,
            timedOutBody: """
                await process.Terminate(timeout.Status);
                return process.Unreachable<object>();
                """,
            occurrenceType: "object"));

        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.All(runResult.Results, static result => Assert.Null(result.Exception));
        Assert.Contains("returns 'Sample.Observation' but requires 'object'", diagnostic.GetMessage());
        Assert.Contains(
            "return observed;",
            diagnostic.Location.SourceTree!.GetText().GetSubText(diagnostic.Location.SourceSpan).ToString());
    }

    [Fact]
    public void Generator_RejectsRuntimeDerivedRecurrencePolicyAtItsSource()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class PollingProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, Input input)
                         {
                             async ProcessTask<string> Poll()
                             {
                                 var observation = await process.Effect<string>(Request, Completed, input.Value);
                                 return observation;
                             }
                             async ProcessTask Exhausted() { }
                             async ProcessTask Stalled() { }
                             var final = await process.RepeatAcrossActivation(
                                 occurrence: Poll(),
                                 continueWhen: observation => observation == "pending",
                                 progress: observation => observation,
                                 policy: input.Policy,
                                 exhausted: Exhausted,
                                 stalled: Stalled);
                             return final;
                         }
                     }

                     public sealed record Input(string Value, ProcessRecurrencePolicy Policy);
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("cannot depend on runtime bindings", diagnostic.GetMessage());
        Assert.Equal(26, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsHostForeachEnumerationAtItsSource()
    {
        var source = """
                     using System;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class HostEnumerationProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string[] input)
                         {
                             foreach (var partition in input)
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch);
                             }
                             return "done";
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("host loops are not supported", diagnostic.GetMessage());
        Assert.Equal(11, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsMutableRecurrenceStateAtItsSource()
    {
        var source = """
                     using System;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class MutableProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             var progress = input;
                             progress = input + "/next";
                             await process.Timer(DateTimeOffset.UnixEpoch);
                             return progress;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("mutable Process-local state is not supported", diagnostic.GetMessage());
        Assert.Equal(12, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsRecursiveProcessLocalCallsAtTheirSource()
    {
        var source = """
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;
                     using Cohesive.Processes.IR;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class RecursiveProcess
                     {
                         private static RequestContractReference Request => null!;
                         private static RequestTerminalOutcomeId Completed => new("completed");

                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Recurse()
                             {
                                 await Recurse();
                             }
                             async ProcessTask<string> Poll()
                             {
                                 await Recurse();
                                 var observation = await process.Effect<string>(Request, Completed, input);
                                 return observation;
                             }
                             async ProcessTask Exhausted() { }
                             async ProcessTask Stalled() { }
                             var final = await process.RepeatAcrossActivation(
                                 Poll(),
                                 observation => observation == "pending",
                                 observation => observation,
                                 new ProcessRecurrencePolicy(3, 1),
                                 Exhausted,
                                 Stalled);
                             return final;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("recursive local Process calls are not supported", diagnostic.GetMessage());
        Assert.Equal(21, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void Generator_RejectsExecutableFlowAfterTrailingBareBranchReturn()
    {
        var source = """
                     using System;
                     using Cohesive.Execution;
                     using Cohesive.Processes.Authoring;

                     namespace Sample;

                     [GenerateProcessDefinition(nameof(Run))]
                     public static partial class InvalidTrailingReturnProcess
                     {
                         private static async ProcessTask<string> Run(ProcessContext process, string input)
                         {
                             async ProcessTask Selected()
                             {
                                 await process.Timer(DateTimeOffset.UnixEpoch);
                                 return;
                                 await process.Timer(DateTimeOffset.UnixEpoch.AddMinutes(1));
                             }
                             async ProcessTask Fallback()
                             {
                             }
                             await process.Choice(
                                 selection: CaseSelection.OrderedFirstMatch,
                                 completeness: BranchCompleteness.Fallback,
                                 cases: [process.When(input == "selected", Selected)],
                                 fallback: Fallback,
                                 id: new("decision/category"));
                             return input;
                         }
                     }
                     """;

        var compilation = CreateCompilation(source);
        var runResult = RunGenerator(compilation, out _);
        var diagnostic = Assert.Single(
            runResult.Results.SelectMany(static result => result.Diagnostics),
            static diagnostic => diagnostic.Id == "COHPC003");

        Assert.Contains("statements after an unconditional return are not supported", diagnostic.GetMessage());
        Assert.Equal(16, diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    static GeneratorDriverRunResult RunGenerator(
        CSharpCompilation compilation,
        out Compilation outputCompilation)
    {
        IIncrementalGenerator generator = new ProcessComputationSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            parseOptions: CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview));
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out outputCompilation,
            out _);
        return driver.GetRunResult();
    }

    static CSharpCompilation CreateCompilation(string source)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            parseOptions,
            path: "/samples/ApproveCustomerProcess.cs");
        return CSharpCompilation.Create(
            assemblyName: "ProcessComputationCompileTimeTests",
            syntaxTrees: [syntaxTree],
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    static string TypedForkSource(int arity)
    {
        var branches = string.Join(
            ", ",
            Enumerable.Range(1, arity).Select(static index => $"Branch{index}()"));
        var functions = string.Join(
            Environment.NewLine,
            Enumerable.Range(1, arity).Select(static index => $$"""
                async ProcessTask<string> Branch{{index}}()
                {
                    var value = await process.Effect<string>(Request, Completed, input);
                    return value;
                }
                """));

        return $$"""
                 using Cohesive.Execution;
                 using Cohesive.Processes.Authoring;

                 namespace Sample;

                 [GenerateProcessDefinition(nameof(Run))]
                 public static partial class TypedForkArity{{arity}}Process
                 {
                     private static RequestContractReference Request => null!;
                     private static RequestTerminalOutcomeId Completed => new("completed");

                     private static async ProcessTask<string> Run(ProcessContext process, string input)
                     {
                         var results = await process.ForkJoin({{branches}});
                         return results.Item{{arity}};

                         {{functions}}
                     }
                 }
                 """;
    }

    static string TypedEffectSource(string switchSections, string beforeEffect = "") => $$"""
        using Cohesive.Execution;
        using Cohesive.Processes.Authoring;

        namespace Sample;

        public sealed record Submission(string DatasetId);
        public sealed record AcceptedPayload(string SubmissionId);
        public sealed record FailurePayload(string Reason);
        public abstract record SubmissionOutcome;
        public sealed record Accepted(AcceptedPayload Payload) : SubmissionOutcome;
        public sealed record Rejected(FailurePayload Payload) : SubmissionOutcome;
        public sealed record SubmissionCases(
            RequestProtocolCase<Accepted, AcceptedPayload> Accepted,
            RequestProtocolCase<Rejected, FailurePayload> Rejected);

        [GenerateProcessDefinition(nameof(Run))]
        public static partial class SubmissionProcess
        {
            private static DurableRequestBindingCatalog Bindings => null!;
            private static RequestProtocol<string, string> Call => null!;
            private static RequestProtocol<Submission, SubmissionOutcome, SubmissionCases> Protocol => null!;

            private static async ProcessTask<string> Run(ProcessContext process, Submission input)
            {
                {{beforeEffect}}
                var outcome = await process.Effect(Protocol, input);
                switch (outcome)
                {
        {{switchSections}}
                }
                return process.Unreachable<string>();
            }
        }
        """;

    static string TypedEffectRecurrenceSource(
        string observedBody,
        string rejectedBody,
        string timedOutBody,
        string occurrenceType = "Observation") => $$"""
        using System;
        using Cohesive.Execution;
        using Cohesive.Processes.Authoring;
        using Cohesive.Processes.IR;

        namespace Sample;

        public sealed record Input(string Value, DateTimeOffset DueAt);
        public sealed record Observation(string Status);
        public abstract record Outcome;
        public sealed record Observed(Observation Payload) : Outcome;
        public sealed record Rejected(Observation Payload) : Outcome;
        public sealed record TimedOut(Observation Payload) : Outcome;
        public sealed record OutcomeCases(
            RequestProtocolCase<Observed, Observation> Observed,
            RequestProtocolCase<Rejected, Observation> Rejected,
            RequestProtocolCase<TimedOut, Observation> TimedOut);

        [GenerateProcessDefinition(nameof(Run))]
        public static partial class PollingProcess
        {
            private static RequestProtocol<Input, Outcome, OutcomeCases> Protocol => null!;

            private static async ProcessTask<string> Run(ProcessContext process, Input input)
            {
                async ProcessTask<{{occurrenceType}}> Observe()
                {
                    var outcome = await process.Effect(Protocol, input);
                    switch (outcome)
                    {
                        case Observed(var observed):
        {{observedBody}}
                        case Rejected(var failure):
        {{rejectedBody}}
                        case TimedOut(var timeout):
        {{timedOutBody}}
                    }
                    return process.Unreachable<{{occurrenceType}}>();
                }

                async ProcessTask Exhausted() { }
                async ProcessTask Stalled() { }

                var final = await process.RepeatAcrossActivation(
                    occurrence: Observe(),
                    continueWhen: observation => false,
                    progress: observation => input.Value,
                    policy: new ProcessRecurrencePolicy(
                        maximumOccurrences: 3,
                        maximumUnchangedProgressOccurrences: 1),
                    exhausted: Exhausted,
                    stalled: Stalled);
                return input.Value;
            }
        }
        """;

    static string CancellationFinalizerSource(string declaration, string additionalMembers = "") => $$"""
        using Cohesive.Execution;
        using Cohesive.Processes.Authoring;
        using Cohesive.Processes.IR;

        namespace Sample;

        [GenerateProcessDefinition(nameof(Run))]
        public static partial class CancellableProcess
        {
            private static ProcessInvocationProtocol<ProcessCancellationFinalizationInput<string>, ProcessCancellationAcknowledgement> Protocol => null!;
            {{additionalMembers}}

            private static async ProcessTask<string> Run(ProcessContext process, string input)
            {
                {{declaration}}
                return input;
            }
        }
        """;

    static ImmutableArray<MetadataReference> GetMetadataReferences()
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic)
            .Where(static assembly => !string.IsNullOrWhiteSpace(assembly.Location))
            .Where(static assembly =>
                assembly.GetName().Name is "System.Private.CoreLib"
                    or "System.Runtime"
                    or "netstandard"
                    or "System.Console"
                    or "System.Linq"
                    or "System.Collections"
                    or "System.Collections.Immutable"
                    or "System.ObjectModel"
                    or "System.Runtime.Extensions")
            .Append(typeof(Binder).Assembly)
            .Append(typeof(System.Text.Json.Serialization.JsonConverterAttribute).Assembly)
            .Append(typeof(Cohesive.Execution.ExecutionDefinitionReference).Assembly)
            .Append(typeof(ProcessContext).Assembly)
            .Append(typeof(Cohesive.Relations.Authoring.Relation<,>).Assembly)
            .Append(typeof(Cohesive.Transitions.Authoring.Transition<,,>).Assembly)
            .Append(typeof(ProcessComputationSourceGenerator).Assembly)
            .Distinct()
            .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location));
        return [.. assemblies];
    }

    static int Count(string value, string fragment)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(fragment, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += fragment.Length;
        }
        return count;
    }
}
