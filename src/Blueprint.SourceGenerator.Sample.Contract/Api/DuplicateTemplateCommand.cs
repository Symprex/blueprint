using System.ComponentModel;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;

namespace Blueprint.SourceGenerator.Sample.Contract.Api;

/// <summary>
/// Duplicates a template under the same name. Demonstrates a lone <see cref="CreatedResult{T}"/>, written as the new
/// template with <c>201 Created</c>, which a client reads back from its content and whose content the link step links.
/// </summary>
[ApiOperations("Templates")]
[RootLink("/templates/duplicates")]
[HttpPost]
[Resource("template", "write")]
[Description("Duplicate a template, answering with the copy.")]
public partial class DuplicateTemplateCommand : ICommand<CreatedResult<TemplateApiResource>>
{
    /// <summary>
    /// The identifier of the template to duplicate.
    /// </summary>
    [Description("The unique identifier of the template to duplicate.")]
    public required string Id { get; set; }
}
