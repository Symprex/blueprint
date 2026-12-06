namespace Blueprint.HttpClient;

/// <summary>
/// The credential a forward that passes its context authenticates with, which also decides the request's
/// <c>Idempotency-Key</c> (#242): a key the call's <c>ModifyRequest</c> set is kept as it is; when the forward's caller has
/// no identity, any other key is left off; otherwise the key the inner operation's own key property carries, else the
/// caller's, is sent derived (#253). Either way it marks the request as decided, so a client's
/// <see cref="ForwardIdempotencyKeyHandler"/> adds nothing of its own.
/// </summary>
/// <param name="credential">The forward's own credential, applied first.</param>
/// <param name="derive">
/// Gives the key to send for the key the inner operation's key property carries, or for <see langword="null"/> when it
/// carries none; <see langword="null"/> when the forward's caller has no identity, and no key of the caller's is sent.
/// </param>
internal sealed class ForwardedIdempotencyKeyCredential(IUpstreamCredential credential, Func<string?, string?>? derive) : IUpstreamCredential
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
        request.Options.Set(DecidedByForward, true);

        // The key is decided before the credential is awaited: deriving it takes the forward's ordinal, which must follow the
        // order the forwards were made in, not the order their credentials complete in, or a retry could swap their keys.
        if (request.Options.TryGetValue(_keySetByCall, out var setByCall) && setByCall)
        {
            await credential.ApplyAsync(request, cancellationToken).ConfigureAwait(false);

            return;
        }

        // The header is the inner operation's key property's, if anything's: the call's ModifyRequest set none.
        var propertyKey = request.Headers.NonValidated.TryGetValues(IdempotencyKeyHeader, out var values) ? values.ToString() : (string?)null;
        var key = derive?.Invoke(propertyKey);

        request.Headers.Remove(IdempotencyKeyHeader);

        await credential.ApplyAsync(request, cancellationToken).ConfigureAwait(false);

        if (key is not null)
        {
            request.Headers.Remove(IdempotencyKeyHeader);
            request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, key);
        }
    }
}
