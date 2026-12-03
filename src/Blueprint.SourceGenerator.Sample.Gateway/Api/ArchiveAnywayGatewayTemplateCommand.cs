using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Archives a template through the upstream template service, as <see cref="ArchiveGatewayTemplateCommand"/> does, but opted
/// out of upstream link gating: its <c>archive-anyway</c> link shows on every template, archived or not, on the gateway's own
/// checks alone, where the service's <c>ArchiveTemplateLinkChecker</c> hides its own on an archived one.
/// </summary>
[Expose<ArchiveTemplateCommand>]
[IgnoreUpstreamLinks]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[Link(typeof(TemplateApiResource), "/templates/{Id}/archive-anyway", Rel = "archive-anyway")]
[Description("Archive a template through the gateway, shown on every template.")]
public partial class ArchiveAnywayGatewayTemplateCommand : ICommand<KeyOnlyResourceEventResult>;
