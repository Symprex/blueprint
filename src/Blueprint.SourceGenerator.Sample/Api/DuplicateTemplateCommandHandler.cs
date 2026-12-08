using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;

namespace Blueprint.SourceGenerator.Sample.Api;

/// <summary>
/// Handles <see cref="DuplicateTemplateCommand"/> by copying the template in the store.
/// </summary>
public sealed class DuplicateTemplateCommandHandler(TemplateStore store)
{
    /// <summary>
    /// Duplicates the template.
    /// </summary>
    /// <param name="command">The command naming the template to duplicate.</param>
    /// <returns>The copy, as a <c>201 Created</c>.</returns>
    public CreatedResult<TemplateApiResource> Handle(DuplicateTemplateCommand command)
    {
        var source = store.GetById(command.Id) ?? throw new NotFoundException("Template not found");

        return new CreatedResult<TemplateApiResource>(store.Create(source.Name, source.HtmlSource, source.PlainTextSource));
    }
}
