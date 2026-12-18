using System.ComponentModel;
using Blueprint.Model;
using Blueprint.Model.Attributes;

namespace Blueprint.SourceGenerator.Sample.Contract.Api;

/// <summary>
/// Gets every template held in one <see cref="TemplateListApiResource"/>. Demonstrates nested resource links: each template
/// is reached only through the list's <see cref="TemplateListApiResource.Templates"/> property, and is linked as a template
/// returned on its own is, its links checked for the caller (a caller who may not archive a template sees no
/// <c>archive</c> link on it).
/// </summary>
[ApiOperations("Templates")]
[Resource("template", "read")]
[RootLink("/template-list")]
[HttpGet]
[Description("List all available templates in one resource.")]
public partial class GetTemplateListQuery : IQuery<TemplateListApiResource>;
