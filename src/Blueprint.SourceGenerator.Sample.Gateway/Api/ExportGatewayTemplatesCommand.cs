using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Queues a template export through the upstream template service. Minimal mode over an inner command that answers a lone
/// <see cref="AcceptedResult{T}"/>: the upstream writes the job as its content with <c>202 Accepted</c>, and the gateway
/// reads it back as that result and answers the same.
/// </summary>
[Expose<ExportTemplatesCommand>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[RootLink("/templates/exports")]
[HttpPost]
[Description("Queue a bulk export of templates through the gateway, answering with the accepted job.")]
public partial class ExportGatewayTemplatesCommand : ICommand<AcceptedResult<ExportJobApiResource>>;
