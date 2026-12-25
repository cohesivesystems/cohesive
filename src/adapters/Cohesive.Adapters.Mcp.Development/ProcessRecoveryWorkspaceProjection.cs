using Cohesive.Sdk.Discovery;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Semantics;

namespace Cohesive.Adapters.Mcp.Development;

/// <summary>Inspectable, integrity-bound projections of compiler-owned recovery assessments.</summary>
/// <remarks>These are derived inspection artifacts, not executable authoring authority. Capability assertions
/// require physical binding validation and conformance testing; an exported report cannot prove runtime behavior.</remarks>
public static class ProcessRecoveryWorkspaceProjection
{
    /// <summary>Version of the workspace inspection projection.</summary>
    public const string Schema = RecoveryProjection.Schema;

    /// <summary>Projects the existing requirement matcher for an exact compiled plan and target profile.</summary>
    /// <param name="plan">Lowered source with explicit compilation guarantees.</param>
    /// <param name="profile">Adapter-owned target evidence.</param>
    /// <returns>Independent JSON for export through SemanticWorkspaceExport.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static JsonElement Export(CompiledProcessPlan plan, ProcessInterpreterCapabilityProfile profile) =>
        RecoveryProjection.Export(plan, profile);
}
