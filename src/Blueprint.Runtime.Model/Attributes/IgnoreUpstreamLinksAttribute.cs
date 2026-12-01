namespace Blueprint.Model.Attributes;

/// <summary>
/// Turns off upstream link gating for a gateway operation (<c>[Expose&lt;TInner&gt;]</c> or <c>[ForwardsTo&lt;TInner&gt;]</c>,
/// or one with <see cref="UpstreamLinksAttribute{TInner}"/>, which it overrides).
/// Without it, a link to the operation shows on a resource the inner service forwarded only where the inner service wrote
/// the rels its own operation links on that resource type. With it, every link to the operation is decided by the gateway's
/// own link checkers alone, and BPGW036 is not reported for the operation.
/// </summary>
/// <remarks>
/// It applies to every link to the operation, not to one: use it where the gateway links the operation to resources the inner
/// operation never links, and so cannot vouch for.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class IgnoreUpstreamLinksAttribute : Attribute;
