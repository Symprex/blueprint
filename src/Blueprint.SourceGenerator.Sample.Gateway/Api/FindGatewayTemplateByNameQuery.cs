using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Finds a template by name through the upstream template service. Minimal mode over an inner query that answers a lone
/// <see cref="OkResult{T}"/>: the gateway answers the template with its own links.
/// </summary>
[Expose<FindTemplateByNameQuery>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[RootLink("/templates/by-name")]
[HttpGet]
[Description("Find the first template with a name through the gateway.")]
public partial class FindGatewayTemplateByNameQuery : IQuery<OkResult<TemplateApiResource>>;
