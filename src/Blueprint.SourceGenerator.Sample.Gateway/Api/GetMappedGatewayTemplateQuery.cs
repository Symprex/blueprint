using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Retrieves a template from the upstream template service as the gateway's own <see cref="GatewayTemplateResource"/>, which a
/// hand-written handler maps it to. The handler carries the links the service wrote on its template onto the mapped one, so
/// that <see cref="ArchiveMappedGatewayTemplateCommand"/>'s link on it shows only where the service showed its own.
/// </summary>
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[RootLink("/mapped-templates/{Id}")]
[HttpGet]
[Description("Retrieve a template from the upstream template service as the gateway's own template resource.")]
public partial class GetMappedGatewayTemplateQuery : IQuery<Results<OkResult<GatewayTemplateResource>, NotFoundResult<GatewayTemplateResource>>>
{
    /// <summary>
    /// The identifier of the upstream template to retrieve.
    /// </summary>
    [Description("The unique identifier of the template.")]
    public required string Id { get; set; }
}
