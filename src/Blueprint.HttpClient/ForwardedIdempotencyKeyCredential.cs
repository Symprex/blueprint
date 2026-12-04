namespace Blueprint.HttpClient;

/// <summary>
/// A forward's credential that also decides the request's <c>Idempotency-Key</c> (#242). With a key, it sends it when the
/// request has none yet: one the inner operation's own key property or the call's <c>ModifyRequest</c> set is kept. With
/// none, the forward's caller has no identity, so it leaves off any key but one the call's <c>ModifyRequest</c> set.
/// </summary>
/// <param name="credential">The forward's own credential, applied first.</param>
/// <param name="key">The key to send, or <see langword="null"/> to send none of the caller's.</param>
internal sealed class ForwardedIdempotencyKeyCredential(IUpstreamCredential credential, string? key) : IUpstreamCredential
{
    /// <summary>
    /// The header the key is sent in, draft-ietf-httpapi-idempotency-key-header's.
    /// </summary>
    internal const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// Set on a request whose <c>ModifyRequest</c> set the key itself, before the inner operation's headers were added.
    /// </summary>
    private static readonly HttpRequestOptionsKey<bool> _keySetByCall = new("Blueprint.IdempotencyKeySetByCall");

    /// <summary>
    /// Gives the call's options with a <c>ModifyRequest</c> that, after the call's own, records whether it set the key.
    /// </summary>
    /// <param name="options">The call's options, or <see langword="null"/>.</param>
    /// <returns>The options to send with.</returns>
    public static CallOptions MarkKeySet(CallOptions? options)
    {
        var modify = options?.ModifyRequest;

        return new CallOptions
        {
            ModifyRequest = request =>
            {
                modify?.Invoke(request);

                if (request.Headers.Contains(IdempotencyKeyHeader))
                {
                    request.Options.Set(_keySetByCall, true);
                }
            },
        };
    }

    /// <inheritdoc />
    public async ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await credential.ApplyAsync(request, cancellationToken).ConfigureAwait(false);

        if (key is null)
        {
            if (!request.Options.TryGetValue(_keySetByCall, out var setByCall) || !setByCall)
            {
                request.Headers.Remove(IdempotencyKeyHeader);
            }
        }
        else if (!request.Headers.Contains(IdempotencyKeyHeader))
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, key);
        }
    }
}
