using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.IR;

// The compiler owns the reference and wire payload. Lean owns the derived condition.
var useSmt = args switch
{
    [] => false,
    ["--smt"] => true,
    _ => throw new ArgumentException("Usage: Bridge [--smt]")
};
var entity = ObjectEntityDefinition.For<Driver>(new("driver"));
var policy = new ActivationPolicy(nameof(Driver.Active), nameof(Driver.RemainingBlockers));
var driver = Expression.Parameter(typeof(Driver), "driver");
var countField = Expression.Property(driver, policy.count);
Expression<Func<Driver, bool, bool>> countEqualsZero = Expression.Lambda<Func<Driver, bool, bool>>(
    Expression.Equal(countField, Expression.Constant(0)), driver, Expression.Parameter(typeof(bool), "command"));
var zero = countEqualsZero.Compile();
var activeFlag = Expression.Lambda<Func<Driver, bool>>(Expression.Property(driver, policy.target), driver).Compile();
bool Valid(Driver state) => !activeFlag(state) || zero(state, true);

var samples = (from active in new[] { false, true }
               from resolved in new[] { false, true }
               from count in new[] { 0, 1, 2, -1, int.MinValue, int.MaxValue }
               select new Driver(active, resolved, count)).ToArray();

try
{
    var (original, derived) = await Check("1", (d, _) => d.OriginalResolved, activate: true, testInvalidInputs: true);
    if (!original.Contains(new Driver(false, true, 1)))
        throw new InvalidOperationException("Expected the original admission counterexample.");
    Console.WriteLine($"Unsafe admission witness: {original.First(d => d.RemainingBlockers == 1)}");

    var (repaired, _) = await Check("2", derived, activate: true, verifyDerivedGuard: true);
    if (repaired.Count != 0)
        throw new InvalidOperationException("Repaired transition admitted an unsafe sample.");
    await Check("3", (d, _) => d.OriginalResolved, activate: false);
}
catch (InvalidOperationException error)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
}

async Task<(List<Driver> Violations, Expression<Func<Driver, bool, bool>> Derived)> Check(
    string revision, Expression<Func<Driver, bool, bool>> guard, bool activate, bool testInvalidInputs = false,
    bool verifyDerivedGuard = false)
{
    var transition = TransitionAuthoring.Create<Driver, bool, bool>(
        entity.Shape, new("driver/reactivate"), new(revision), t => t
            .Requires(new("activation-eligibility"), guard, (driver, command) => false)
            .Set(new("activate"), driver => driver.Active, activate)
            .Return(new("activated"), TransitionOutcomeDisposition.Applied, true));
    var runner = OfflineTransition.Prepare(transition);
    var plan = runner.Plan;
    var request = JsonSerializer.SerializeToNode(new
    {
        reference = plan.DefinitionReference,
        definition = plan.Document.Definition,
        policy,
        samples
    })!;
    var result = await Analyze(request);
    foreach (var key in new[] { "reference", "policy" })
        if (!JsonNode.DeepEquals(request[key], result[key]))
            throw new InvalidOperationException($"Mismatched {key}.");
    var condition = result["condition"]!.GetValue<string>();
    Expression<Func<Driver, bool, bool>> predicate = condition switch
    {
        "countEqualsZero" => countEqualsZero,
        "true" => (_, _) => true,
        _ => throw new InvalidOperationException("Unsupported condition.")
    };
    var evaluate = predicate.Compile();
    var rows = result["samples"]!.AsArray();
    if (rows.Count != samples.Length)
        throw new InvalidOperationException("Wrong result count.");
    var violations = new List<Driver>();
    for (var i = 0; i < samples.Length; i++)
    {
        var d = samples[i];
        var (actualAfter, outcome, decision) = runner.Execute(d, input: true, new($"check-{i}"));
        var safe = evaluate(d, true);
        var row = rows[i]!;
        var expected = row["decision"]!;
        if (decision.Kind.ToString() != expected["kind"]!.GetValue<string>()
            || outcome != expected["outcome"]!.GetValue<bool>()
            || safe != row["safe"]!.GetValue<bool>() || safe != Valid(d with { Active = activate })
            || (verifyDerivedGuard && decision.IsAccepted != safe))
            throw new InvalidOperationException($"Decision mismatch at {d} {decision.Kind} {decision.Patch.Length} {row}.");
        if (decision.IsAccepted)
        {
            var after = expected["after"]!.Deserialize<Driver>();
            if (after != actualAfter || after != (d with { Active = activate }))
                throw new InvalidOperationException($"Patch mismatch at {d}.");
            if (Valid(d) && !Valid(actualAfter))
                violations.Add(d);
        }
    }
    Console.WriteLine($"Revision {revision}: {samples.Length} matched, WP {condition}, {violations.Count} unsafe admissions from valid states.");
    if (useSmt)
    {
        var report = result["smt"]!;
        var status = report["status"]!.GetValue<string>();
        Console.WriteLine($"Revision {revision} SMT {report.ToJsonString()}");
        // The fixture covers both flags and both integer equivalence classes (zero and nonzero).
        if (status != (violations.Count > 0 ? "sat" : "unsat"))
            throw new InvalidOperationException($"Solver disagrees with activation cases: {report}.");
        if (status == "sat")
        {
            var witness = report["before"]!.Deserialize<Driver>()!;
            var replay = runner.Execute(witness, input: true, new("smt-witness"));
            if (!replay.Decision.IsAccepted || !Valid(witness) || Valid(replay.State)
                || replay.State != report["after"]!.Deserialize<Driver>())
                throw new InvalidOperationException($"C# failed to reproduce the SMT violation at {witness}.");
        }
    }
    if (testInvalidInputs)
    {
        var bad = request.DeepClone();
        bad["definition"]!["preconditions"]![0]!["predicate"]!["$expr"] = "parameter";
        await Analyze(bad, expectedFailure: "unsupported predicate");
        bad = request.DeepClone();
        bad["definition"]!["preconditions"]![0]!["predicate"] = new JsonObject
        {
            ["$expr"] = "binary", ["operator"] = "Add",
            ["left"] = request["definition"]!["preconditions"]![0]!["predicate"]!.DeepClone()
        };
        await Analyze(bad, expectedFailure: "expected field equality");
        bad = request.DeepClone();
        bad["definition"]!["invariants"]!.AsArray().Add(new JsonObject());
        await Analyze(bad, expectedFailure: "embedded invariants unsupported");
        bad = request.DeepClone();
        bad["definition"]!["body"]!["steps"]![0]!["operation"]!["$patch"] = "increment";
        await Analyze(bad, expectedFailure: "unsupported update");
        bad = request.DeepClone();
        bad["policy"]!["count"] = nameof(Driver.Active);
        await Analyze(bad, expectedFailure: "wrong scalar kind");
    }
    return (violations, predicate);
}

async Task<JsonNode> Analyze(JsonNode request, string? expectedFailure = null)
{
    var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "cohesive-check"))
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    if (useSmt)
        start.ArgumentList.Add("--smt");
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    await process.StandardInput.WriteAsync(request.ToJsonString());
    process.StandardInput.Close();
    await process.WaitForExitAsync();
    if (expectedFailure is not null && process.ExitCode == 1 && (await error).Contains(expectedFailure, StringComparison.Ordinal))
        return new JsonObject();
    if (process.ExitCode != 0 || expectedFailure is not null)
        throw new InvalidOperationException($"Unexpected Lean result: {await error}");
    return JsonNode.Parse(await output)!;
}

internal sealed record Driver(bool Active, bool OriginalResolved, int RemainingBlockers);
internal sealed record ActivationPolicy(string target, string count);
