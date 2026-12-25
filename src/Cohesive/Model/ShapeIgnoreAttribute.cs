namespace Cohesive.Model;

/// <summary>
/// Excludes a property from inferred CLR shapes and reflected observations without
/// changing its JSON contract. Use for values computed entirely from mapped fields.
/// Changes to the getter do not change the plan fingerprint. Rebuild persisted
/// documents explicitly when changing the computation.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true)]
public sealed class ShapeIgnoreAttribute : Attribute;
