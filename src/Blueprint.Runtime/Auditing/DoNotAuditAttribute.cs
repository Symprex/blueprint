namespace Blueprint.Auditing;

/// <summary>
/// Marks an operation class or property to opt out of automatic audit recording.
/// When applied to a class, the audit completion observer (registered by <c>AddBlueprintApi</c>) does not apply to it,
/// so its <see cref="IAuditSink"/> is not called for the decorated operation, whether or not one is registered.
/// When applied to a property, the audit sink should exclude that property's value from the audit record
/// (e.g. to protect sensitive data such as credentials or PII).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = false)]
public sealed class DoNotAuditAttribute : Attribute;
