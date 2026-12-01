using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Archives a template through the upstream template service, from the gateway's own <see cref="GatewayTemplateResource"/>,
/// with a hand-written handler. Its <c>archive</c> link is gated on the service's <see cref="ArchiveTemplateCommand"/>, as an
/// <c>[Expose&lt;TInner&gt;]</c> operation's is with no attribute: it shows on a mapped template only where the service wrote
/// its own <c>archive</c> link on the template it was mapped from, which its <c>ArchiveTemplateLinkChecker</c> hides on an
/// archived one. The rel is named because the service's command links only its own template type, never the gateway's.
/// </summary>
[UpstreamLinks<ArchiveTemplateCommand>(Rel = "archive")]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[Link(typeof(GatewayTemplateResource), "/mapped-templates/{Id}/archive", Rel = "archive")]
[HttpDelete]
[Description("Archive a template through the gateway, from the gateway's own template resource.")]
public partial class ArchiveMappedGatewayTemplateCommand : ICommand<KeyOnlyResourceEventResult>
{
    /// <summary>
    /// The identifier of the upstream template to archive (bound from the route).
    /// </summary>
    [Description("The unique identifier of the template to archive.")]
    public required string Id { get; set; }
}
