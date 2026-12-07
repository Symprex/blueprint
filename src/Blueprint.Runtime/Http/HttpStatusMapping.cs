using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.Runtime.Http;

/// <summary>
/// Maps an <see cref="OperationResult"/> to the HTTP status <see cref="HttpOperationResultExecutor"/> writes for it, without
/// writing it, so a caller that must know the status before the response is written (a completion observer) agrees with
/// the response.
/// </summary>
public static class HttpStatusMapping
{
    /// <summary>
    /// Gets the HTTP status <see cref="HttpOperationResultExecutor.TryExecuteAsync"/> writes for <paramref name="result"/>.
    /// </summary>
    /// <remarks>
    /// The executor itself takes its statuses from here, so the two cannot diverge. A <see cref="ValidationFailedResult"/> or
    /// <see cref="UnhandledExceptionResult"/> is given its 422 or its exception's status, as the executor writes them for an
    /// operation that declares the failure outcome. A <see cref="ProxyResult"/> writes itself, but always with the
    /// downstream response's status, which it holds as its <see cref="HttpResult.StatusCode"/> from the moment it is made.
    /// </remarks>
    /// <param name="result">The semantic result.</param>
    /// <returns>
    /// The status the executor writes, or <see langword="null"/> when the executor writes none of its own: a result that
    /// has already written the response or wrote none, or one that writes itself (an <see cref="HttpResult"/> other than a
    /// <see cref="PlainTextResult"/> or <see cref="ProxyResult"/>).
    /// </returns>
    public static int? GetStatusCode(OperationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result switch
        {
            INotModifiedResult => StatusCodes.Status304NotModified,
            OkResult => StatusCodes.Status200OK,
            HttpNoContentResult => StatusCodes.Status204NoContent,
            HttpAcceptedResult => StatusCodes.Status202Accepted,
            KeyOnlyResourceEventResult keyOnlyEvent => MapChangeTypeToStatusCode(keyOnlyEvent.ChangeType),
            StatusCodeResult statusCodeResult => statusCodeResult.StatusCode,
            RedirectResult redirectResult => redirectResult.StatusCode,
            UnauthenticatedResult => StatusCodes.Status401Unauthorized,
            ForbiddenResult => StatusCodes.Status403Forbidden,
            UnsupportedMediaTypeResult => StatusCodes.Status415UnsupportedMediaType,
            ValidationFailedResult => StatusCodes.Status422UnprocessableEntity,
            BindingFailureResult => StatusCodes.Status400BadRequest,
            CreatedResult => StatusCodes.Status201Created,
            AcceptedResult => StatusCodes.Status202Accepted,
            ConflictResult => StatusCodes.Status409Conflict,
            NotFoundResult => StatusCodes.Status404NotFound,
            UnhandledExceptionResult unhandledExceptionResult => GetExceptionStatusCode(unhandledExceptionResult.Exception),
            IDeferredResourceEventResult deferredEvent => MapChangeTypeToStatusCode(deferredEvent.ChangeType),
            ResourceEventResult resourceEventResult => MapChangeTypeToStatusCode(resourceEventResult.ChangeType),
            PlainTextResult plainTextResult => (int)plainTextResult.StatusCode,
            ProxyResult proxyResult => (int)proxyResult.StatusCode,
            FileStreamResult => StatusCodes.Status200OK,
            ResourceEvent => StatusCodes.Status200OK,
            _ => null,
        };
    }

    /// <summary>Gets the status an exception is written with: an <see cref="ApiException"/>'s own, otherwise a 500.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The status.</returns>
    internal static int GetExceptionStatusCode(Exception exception)
    {
        return exception is ApiException apiException ? apiException.HttpStatus : StatusCodes.Status500InternalServerError;
    }

    private static int MapChangeTypeToStatusCode(ChangeType changeType)
    {
        return changeType switch
        {
            ChangeType.Created => StatusCodes.Status201Created,
            ChangeType.Updated => StatusCodes.Status200OK,
            ChangeType.Deleted => StatusCodes.Status204NoContent,
            _ => StatusCodes.Status200OK,
        };
    }
}
