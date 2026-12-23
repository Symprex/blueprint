using Blueprint.SourceGenerator.Sample.Contract.Api;

namespace Blueprint.SourceGenerator.Sample.Api;

/// <summary>
/// Handles the <see cref="GetTemplateListQuery"/> by returning all templates from the shared store in one list resource.
/// </summary>
public class GetTemplateListQueryHandler(TemplateStore store)
{
    /// <summary>
    /// Returns all templates currently in the store, held in a <see cref="TemplateListApiResource"/>.
    /// </summary>
    /// <param name="query">The list templates query.</param>
    /// <returns>The list resource holding every template.</returns>
    public TemplateListApiResource Handle(GetTemplateListQuery query)
    {
        // Each template is made for this response, as one read from a database is: the store's own instances keep the links
        // of every response they were written in, and links are the caller's, so this list would show them another's.
        var templates = store.GetAll()
            .Select(static t => new TemplateApiResource(t.Id, t.Name, t.HtmlSource, t.PlainTextSource, t.Owner?.Id ?? "owner-1")
            {
                IsArchived = t.IsArchived,
                CreatedAt = t.CreatedAt,
                ModifiedAt = t.ModifiedAt,
                DefaultSortOrder = t.DefaultSortOrder,
                OverrideSortOrder = t.OverrideSortOrder,
            })
            .ToArray();

        return new TemplateListApiResource(templates);
    }
}
