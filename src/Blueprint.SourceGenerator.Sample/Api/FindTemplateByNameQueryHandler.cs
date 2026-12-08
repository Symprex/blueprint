using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;

namespace Blueprint.SourceGenerator.Sample.Api;

/// <summary>
/// Handles <see cref="FindTemplateByNameQuery"/> from the store.
/// </summary>
public sealed class FindTemplateByNameQueryHandler(TemplateStore store)
{
    /// <summary>
    /// Finds the template.
    /// </summary>
    /// <param name="query">The query naming the template.</param>
    /// <returns>The first template with the name.</returns>
    public OkResult<TemplateApiResource> Handle(FindTemplateByNameQuery query)
    {
        var template = store.GetAll().Where(t => t.Name == query.Name).MinBy(static t => t.Id, StringComparer.Ordinal)
            ?? throw new NotFoundException("Template not found");

        return new OkResult<TemplateApiResource>(template);
    }
}
