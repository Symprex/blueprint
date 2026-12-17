using Blueprint.Http;
using Blueprint.SourceGenerator.Sample.Contract.Api;

namespace Blueprint.SourceGenerator.Sample.Api;

/// <summary>
/// Handles <see cref="DiscardTemplateCommand"/> by removing the template and answering with a deletion made from its URL, so
/// the event carries an href and no data. A published template is refused with
/// <see cref="DiscardTemplateCommand.Published"/>.
/// </summary>
public sealed class DiscardTemplateCommandHandler(TemplateStore store)
{
    /// <summary>
    /// Removes the template and signals its deletion.
    /// </summary>
    /// <param name="command">The command naming the template.</param>
    /// <returns>The deletion, made from the template's URL.</returns>
    public ResourceEvent<TemplateApiResource> Handle(DiscardTemplateCommand command)
    {
        if (store.IsPublished(command.Id))
        {
            throw DiscardTemplateCommand.Published.Create($"Template '{command.Id}' is published and cannot be discarded.");
        }

        store.Delete(command.Id);

        return ResourceDeleted<TemplateApiResource>.ForHref(GetTemplateQuery.Http.BuildUrl(new GetTemplateQuery { Id = command.Id }));
    }
}
