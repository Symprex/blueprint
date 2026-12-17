using System.ComponentModel;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;

namespace Blueprint.SourceGenerator.Sample.Contract.Api;

/// <summary>
/// Finds the first template with a name. Demonstrates a lone <see cref="OkResult{T}"/>, written as the template with
/// <c>200 OK</c>, which a client reads back from its content.
/// </summary>
[ApiOperations("Templates")]
[RootLink("/templates/by-name")]
[HttpGet]
[Resource("template", "read")]
[Description("Find the first template with a name.")]
public partial class FindTemplateByNameQuery : IQuery<OkResult<TemplateApiResource>>
{
    /// <summary>
    /// The name of the template to find.
    /// </summary>
    [Description("The name of the template to find.")]
    public required string Name { get; set; }
}
