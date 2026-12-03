namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Reads a template from the template service and maps it to the gateway's own resource type. It forwards through the
/// transport of <see cref="TemplateServiceApi"/>, as an <c>[Expose&lt;TInner&gt;]</c> operation's generated forward does,
/// which records on the template it reads the links the service wrote on it with the caller's credential;
/// <see cref="UpstreamLinkEvidence.CopyTo"/> carries that onto the mapped resource. Without it, the mapped resource would
/// be one the gateway built itself, whose links its own checks alone decide.
/// </summary>
public class GetMappedGatewayTemplateQueryHandler
{
    /// <summary>
    /// Reads the template upstream and maps it, with the links the service wrote on it.
    /// </summary>
    /// <param name="query">The gateway query containing the template identifier.</param>
    /// <param name="context">The operation's context, whose caller's credential the forward sends.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The mapped template, or not-found when the service has no such template.</returns>
    public async Task<Results<OkResult<GatewayTemplateResource>, NotFoundResult<GatewayTemplateResource>>> Handle(
        GetMappedGatewayTemplateQuery query,
        ApiOperationContext context,
        CancellationToken cancellationToken)
    {
        var upstream = await BlueprintClientTransport.Create<TemplateServiceApi>(context.ServiceProvider)
            .ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(
                context,
                new GetTemplateQuery { Id = query.Id },
                cancellationToken: cancellationToken);

        if (!upstream.IsT1)
        {
            return new NotFoundResult<GatewayTemplateResource>(new GatewayTemplateResource { Id = query.Id, Name = string.Empty });
        }

        var template = upstream.AsT1.Content;
        var mapped = new GatewayTemplateResource
        {
            Id = template.Id,
            Name = template.Name,
            IsArchived = template.IsArchived,
        };

        UpstreamLinkEvidence.CopyTo(template, mapped);

        return new OkResult<GatewayTemplateResource>(mapped);
    }
}
