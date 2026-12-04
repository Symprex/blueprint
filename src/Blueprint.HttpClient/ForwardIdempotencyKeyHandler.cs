using Blueprint.Runtime.Exec;
using Microsoft.AspNetCore.Http;

namespace Blueprint.HttpClient;

/// <summary>
/// The handler <see cref="ForwardIdempotencyKeyHttpClientBuilderExtensions.ForwardIdempotencyKey"/> adds to a client (#251):
/// a request with no <c>Idempotency-Key</c> of its own, sent while a Blueprint operation serves an HTTP request, is given
/// the key that request sent, derived for the operation the request carries exactly as a forward derives it.
/// </summary>
/// <param name="accessor">The accessor of the HTTP request being served.</param>
internal sealed class ForwardIdempotencyKeyHandler(IHttpContextAccessor accessor) : DelegatingHandler
{
    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // A key the request already has wins: one the call set, the operation's own key property, or a forward's. A forward
        // that passes its context decided its key itself, sending none from a nested execution, which ignores the root's.
        if (!request.Headers.Contains(ForwardedIdempotencyKeyCredential.IdempotencyKeyHeader)
            && !(request.Options.TryGetValue(ForwardedIdempotencyKeyCredential.DecidedByForward, out var decided) && decided)
            && accessor.HttpContext?.Features.Get<ApiOperationContext>() is { } context
            && request.Options.TryGetValue(BlueprintRequestOptions.Operation, out var operation)
            && BlueprintHttpClient.GetForwardedIdempotencyKey(context, operation.GetType()) is { } key)
        {
            request.Headers.TryAddWithoutValidation(ForwardedIdempotencyKeyCredential.IdempotencyKeyHeader, key);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
