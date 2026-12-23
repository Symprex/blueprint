using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Gets every template of the upstream template service held in one resource. Minimal mode: each template is reached only
/// through the list's property, and the gateway's links on it follow the links the service wrote on that template, as they
/// do on one returned on its own.
/// </summary>
[Expose<GetTemplateListQuery>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[RootLink("/template-list")]
[HttpGet]
[Description("List all templates from the upstream template service in one resource via the gateway.")]
public partial class GetGatewayTemplateListQuery : IQuery<TemplateListApiResource>;
