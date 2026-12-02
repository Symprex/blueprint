using System.ComponentModel;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Persistence;
using Blueprint.Retry;

namespace Blueprint.SourceGenerator.Sample.Contract.Api;

/// <summary>
/// Starts an export job for the templates matching the optional filter. Send an <c>Idempotency-Key</c> header, and a
/// repeat of the request returns the first answer without starting another job.
/// </summary>
// Opts in to the idempotency store (docs/integration-packages.md): the key property, bound from the header, and the rerun a
// concurrent duplicate needs. The caller must be known, so the operation is authenticated.
[ApiOperations("Templates")]
[RootLink("/templates/export-jobs")]
[HttpPost]
[MustBeAuthenticated]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
[Description("Start an export job for templates, safe to repeat with the same Idempotency-Key.")]
public partial class StartTemplateExportCommand : ICommand<ExportJobApiResource>
{
    /// <summary>
    /// The client's key for this request.
    /// </summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    [Description("A unique key for this request. Repeating the request with the same key returns the first response.")]
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// An optional name filter to restrict which templates are included in the export.
    /// </summary>
    [Description("Optional name filter to restrict exported templates.")]
    public string? NameFilter { get; set; }
}
