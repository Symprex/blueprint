namespace Blueprint.HttpClient;

/// <summary>
/// The credential a forward that passes its context authenticates with, which also decides the request's
/// <c>Idempotency-Key</c> (#242): with a key, it sends it when the request has none yet, keeping one the inner operation's
/// own key property or the call's <c>ModifyRequest</c> set; when the forward's caller has no identity, it leaves off any key
/// but one the call's <c>ModifyRequest</c> set; otherwise it leaves the request's key as it is. Either way it marks the
/// request as decided, so a client's <see cref="ForwardIdempotencyKeyHandler"/> adds nothing of its own.
/// </summary>
/// <param name="credential">The forward's own credential, applied first.</param>
/// <param name="key">The key to send, or <see langword="null"/> for none of the caller's.</param>
/// <param name="callerHasIdentity">Whether the forward's caller has an identity; without one, no key of the caller's is sent.</param>
internal sealed class ForwardedIdempotencyKeyCredential(IUpstreamCredential credential, string? key, bool callerHasIdentity) : IUpstreamCredential
{
    /// <summary>
    /// The header the key is sent in, draft-ietf-httpapi-idempotency-key-header's.
    /// </summary>
    internal const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// Set on a request a forward that passes its context sent, whose key it decided.
    /// </summary>
    internal static readonly HttpRequestOptionsKey<bool> DecidedByForward = new("Blueprint.IdempotencyKeyDecidedByForward");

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

        request.Options.Set(DecidedByForward, true);

        if (!callerHasIdentity)
        {
            if (!request.Options.TryGetValue(_keySetByCall, out var setByCall) || !setByCall)
            {
                request.Headers.Remove(IdempotencyKeyHeader);
            }
        }
        else if (key is not null && !request.Headers.Contains(IdempotencyKeyHeader))
        {
            request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, key);
        }
    }
}
