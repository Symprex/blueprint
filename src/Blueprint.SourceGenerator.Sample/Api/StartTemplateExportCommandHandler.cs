using Blueprint.SourceGenerator.Sample.Contract.Api;

namespace Blueprint.SourceGenerator.Sample.Api;

/// <summary>
/// Handles the <see cref="StartTemplateExportCommand"/> by starting an export job. Opted in to the idempotency store, so a
/// repeat of the same <c>Idempotency-Key</c> gets this job's reference again rather than starting a second.
/// </summary>
public class StartTemplateExportCommandHandler
{
    /// <summary>
    /// Starts the export job and returns its tracking reference.
    /// </summary>
    /// <param name="command">The export command with optional filtering.</param>
    /// <returns>The export job reference.</returns>
    public ExportJobApiResource Handle(StartTemplateExportCommand command)
    {
        return new ExportJobApiResource
        {
            JobId = Guid.NewGuid().ToString("N")[..12],
            EstimatedSeconds = 30,
        };
    }
}
