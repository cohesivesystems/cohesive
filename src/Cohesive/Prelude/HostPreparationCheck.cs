namespace Cohesive.Prelude;

/// <summary>A side-effect-free binding check explicitly contributed by an adapter during host registration.</summary>
/// <remarks>Resolve dependencies in Validate, so registration failures appear as individual check results.</remarks>
public sealed record HostPreparationCheck(string Name, Action Validate);
