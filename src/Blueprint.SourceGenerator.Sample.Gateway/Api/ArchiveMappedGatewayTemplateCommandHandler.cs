namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Archives a template by forwarding the template service's <see cref="ArchiveTemplateCommand"/> through the transport of
/// <see cref="TemplateServiceApi"/>, the client that includes it, with the caller's credential.
/// </summary>
public class ArchiveMappedGatewayTemplateCommandHandler
{
    /// <summary>
    /// Forwards the archive upstream.
    /// </summary>
    /// <param name="command">The gateway command containing the template identifier.</param>
    /// <param name="context">The operation's context, whose caller's credential the forward sends.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The service's key-only event, answered with no body.</returns>
    public Task<KeyOnlyResourceEventResult> Handle(
        ArchiveMappedGatewayTemplateCommand command,
        ApiOperationContext context,
        CancellationToken cancellationToken)
    {
        return BlueprintClientTransport.Create<TemplateServiceApi>(context.ServiceProvider)
            .ForwardAsync<ArchiveTemplateCommand, KeyOnlyResourceEventResult>(
                context,
                new ArchiveTemplateCommand { Id = command.Id },
                cancellationToken: cancellationToken);
    }
}
