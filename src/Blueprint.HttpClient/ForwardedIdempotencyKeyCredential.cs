namespace Blueprint.HttpClient;

/// <summary>
/// A forward's credential that also sends on its caller's idempotency key as the request's <c>Idempotency-Key</c>, when the
/// request has none yet (#242): one the inner operation's own key property or the call's <c>ModifyRequest</c> set is kept.
/// </summary>
/// <param name="credential">The forward's own credential, applied first.</param>
/// <param name="key">The caller's key.</param>
internal sealed class ForwardedIdempotencyKeyCredential(IUpstreamCredential credential, string key) : IUpstreamCredential
{
    /// <summary>
    /// The header the key is sent in, draft-ietf-httpapi-idempotency-key-header's.
    /// </summary>
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <inheritdoc />
    public async ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await credential.ApplyAsync(request, cancellationToken).ConfigureAwait(false);

        if (!request.Headers.Contains(IdempotencyKeyHeader))
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, key);
        }
    }
}
