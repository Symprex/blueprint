using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Archives a template through the upstream template service. Minimal mode, declaring no HTTP method: it takes its inner
/// command's DELETE. Its <c>archive</c> link shows on a template only where the template service showed its own: the
/// service's <c>ArchiveTemplateLinkChecker</c> hides that on an archived template, and the gateway, which restates no such
/// check, hides its link with it, by the rels the service wrote on the template it forwarded.
/// </summary>
[Expose<ArchiveTemplateCommand>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[Link(typeof(TemplateApiResource), "/templates/{Id}/archive", Rel = "archive")]
[Description("Archive a template through the gateway.")]
public partial class ArchiveGatewayTemplateCommand : ICommand<KeyOnlyResourceEventResult>;
