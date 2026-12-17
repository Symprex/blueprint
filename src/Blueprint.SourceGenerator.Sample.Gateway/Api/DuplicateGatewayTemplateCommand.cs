using System.ComponentModel;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Gateway.Api;

/// <summary>
/// Duplicates a template through the upstream template service. Minimal mode over an inner command that answers a lone
/// <see cref="CreatedResult{T}"/>: the gateway answers the copy with <c>201 Created</c> and its own links.
/// </summary>
[Expose<DuplicateTemplateCommand>]
[ApiOperations("GatewayTemplates")]
[MustBeAuthenticated]
[RootLink("/templates/duplicates")]
[HttpPost]
[Description("Duplicate a template through the gateway, answering with the copy.")]
public partial class DuplicateGatewayTemplateCommand : ICommand<CreatedResult<TemplateApiResource>>;
