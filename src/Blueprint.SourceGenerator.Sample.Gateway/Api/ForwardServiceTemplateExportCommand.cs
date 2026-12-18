using System.ComponentModel;
using Blueprint.Idempotency;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Starts a template export job through a hand-written forward, as the gateway's own service identity. Its key is marked
/// <c>[IdempotencyKey(Forwarded = true)]</c>: the gateway stores nothing and copies the key into the inner command, whose
/// forward sends it derived from the caller (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide keys).
/// </summary>
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[UpstreamCredential<ServiceTokenCredentialStrategy>]
[RootLink("/service/templates/forwarded-export-jobs")]
[HttpPost]
[Description("Start a template export job through a hand-written forward as the gateway's service identity.")]
public partial class ForwardServiceTemplateExportCommand : ICommand<ExportJobApiResource>
{
    /// <summary>
    /// The client's key for this request, sent on to the inner service.
    /// </summary>
    [IdempotencyKey(Forwarded = true)]
    [Description("A unique key for this request. Repeating the request with the same key returns the first response.")]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>
    /// An optional name filter to restrict which templates are included in the export.
    /// </summary>
    [Description("Optional name filter to restrict exported templates.")]
    public string? NameFilter { get; set; }
}

/// <summary>
/// Handles <see cref="ForwardServiceTemplateExportCommand"/> by forwarding a fresh <see cref="StartTemplateExportCommand"/>
/// with the operation's context, so its <see cref="UpstreamCredentialAttribute{TCredential}"/> chooses the credential.
/// </summary>
public class ForwardServiceTemplateExportCommandHandler(BlueprintHttpClient<SampleBlueprintApp> upstreamClient)
{
    /// <summary>
    /// Forwards the command.
    /// </summary>
    /// <param name="command">The gateway command.</param>
    /// <param name="context">The gateway operation being served.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The upstream export job.</returns>
    public Task<ExportJobApiResource> Handle(
        ForwardServiceTemplateExportCommand command,
        ApiOperationContext context,
        CancellationToken cancellationToken)
    {
        return upstreamClient.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(
            context,
            new StartTemplateExportCommand { IdempotencyKey = command.IdempotencyKey, NameFilter = command.NameFilter },
            cancellationToken: cancellationToken);
    }
}
