using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// What an operation with an <see cref="IdempotencyKeyAttribute"/> property answered a key with, kept by an
/// <see cref="IIdempotencyStore"/> so a repeat of the request is answered again from it (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// <para>
/// The tenant is not part of the record: the store keeps each tenant's records apart, as Marten's conjoined tenancy does,
/// so a key is scoped to the operation, the caller and the tenant.
/// </para>
/// <para>
/// Shaped for an inbox too: a message handler's record is scoped by the handler's name, keyed by the message id, and has
/// no <see cref="Content"/>, which says only that the message was processed.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class IdempotencyRecord
{
    /// <summary>
    /// Gets or sets the record's id, made by <see cref="CreateId"/> from its scope, caller and key.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lowercase hex SHA-256 of the request that was answered, so a repeat of the key with a different
    /// request can be told apart from a repeat of the request.
    /// </summary>
    public string RequestHash { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the status code the result answered with.
    /// </summary>
    public int StatusCode { get; set; }

    /// <summary>
    /// Gets or sets the headers the result set, each with its values kept apart, so a header set more than once, such as
    /// <c>Set-Cookie</c>, is answered again as it was.
    /// </summary>
    public Dictionary<string, string[]> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the result's content as JSON, written with the app's serializer and read back as the operation's
    /// declared result type, or <see langword="null"/> when the result had none, which for a message says only that it was
    /// processed. A resource's <c>$links</c> in it are those the resource was read with from another service, if any, and its
    /// <c>$ownLinks</c> those the handler added, if any; a replay makes the rest again.
    /// </summary>
    public string? Content { get; set; }

    /// <summary>
    /// Gets or sets the resource event the result was, without its <c>SecureData</c>, or <see langword="null"/> for any other
    /// result (#213). Its data, when the handler gave it, is <see cref="Content"/>.
    /// </summary>
    public IdempotencyResourceEvent? ResourceEvent { get; set; }

    /// <summary>
    /// Gets or sets when the result was recorded.
    /// </summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets when the record stops counting: from then a repeat of the key is run again, and its record replaces
    /// this one.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// Makes the id of the record of <paramref name="key"/> sent by <paramref name="caller"/> to <paramref name="scope"/>:
    /// <c>{scope}/{caller}/{key}</c>, each part with its <c>%</c> written <c>%25</c> and its <c>/</c> written <c>%2F</c>.
    /// </summary>
    /// <remarks>
    /// Escaping the parts keeps two triples from sharing an id. The key is the client's to choose, and a caller id may hold a
    /// slash (Marten's <c>users/1</c>), so joined as they are the key <c>1/k</c> of caller <c>users</c> would be the key
    /// <c>k</c> of caller <c>users/1</c>, and one caller would be answered with the other's result.
    /// </remarks>
    /// <param name="scope">The operation type's full name (a message handler's name, for an inbox).</param>
    /// <param name="caller">The caller's id.</param>
    /// <param name="key">The key the caller sent.</param>
    /// <returns>The id.</returns>
    /// <exception cref="ArgumentException">A part is <see langword="null"/> or empty.</exception>
    public static string CreateId(string scope, string caller, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(caller);
        ArgumentException.ThrowIfNullOrEmpty(key);

        return Escape(scope) + "/" + Escape(caller) + "/" + Escape(key);

        static string Escape(string part)
        {
            return part.Replace("%", "%25", StringComparison.Ordinal).Replace("/", "%2F", StringComparison.Ordinal);
        }
    }
}
