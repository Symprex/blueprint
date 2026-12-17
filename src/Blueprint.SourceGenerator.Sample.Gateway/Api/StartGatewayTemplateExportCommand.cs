using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Starts a template export job through the upstream template service. Minimal mode over an inner command that opts in to
/// the idempotency store: the <c>Idempotency-Key</c> header the gateway binds from its caller is sent on to the inner
/// service as the same header (Symprex/blueprint#120), so a repeat through the gateway gets the first job again. The gateway
/// itself keeps no idempotency record; the inner service does.
/// </summary>
[Expose<StartTemplateExportCommand>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[RootLink("/templates/export-jobs")]
[HttpPost]
[Description("Start a template export job through the gateway, safe to repeat with the same Idempotency-Key.")]
public partial class StartGatewayTemplateExportCommand : ICommand<ExportJobApiResource>;
