using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Starts a template export job through the upstream template service as the gateway's own service identity rather than as
/// the caller. The inner service sees every caller as that one identity, so the <c>Idempotency-Key</c> the inner command's
/// key property carries is sent derived from the caller (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide keys): two callers who choose one key start a
/// job each, and a caller's repeat gets its own first job again.
/// </summary>
/// <remarks>
/// The upstream authorises the service identity, not the caller, so the gateway authenticates the caller itself.
/// </remarks>
[Expose<StartTemplateExportCommand>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[UpstreamCredential<ServiceTokenCredentialStrategy>]
[RootLink("/service/templates/export-jobs")]
[HttpPost]
[Description("Start a template export job through the gateway's service identity, safe to repeat with the same Idempotency-Key.")]
public partial class StartServiceTemplateExportCommand : ICommand<ExportJobApiResource>;
