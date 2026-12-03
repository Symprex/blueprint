namespace Blueprint.Runtime.Exec;

/// <summary>
/// A request to an operation with a <c>Blueprint.Idempotency.IdempotencyKeyAttribute</c> property, as its generated
/// pipeline looks it up and records it: the scope, caller and key its record is found by, and the hash that tells a repeat
/// of the request from another request sent with the same key.
/// </summary>
/// <remarks>
/// Made once per attempt by <see cref="PipelineHelpers.CreateIdempotentRequest"/>, before the unit of work begins, and
/// handed to <see cref="PipelineHelpers.FindIdempotentReplayAsync{TContent}"/> and
/// <see cref="PipelineHelpers.AddIdempotencyRecord"/>, so the lookup and the record agree on what the request was.
/// </remarks>
public sealed class IdempotentRequest
{
    /// <summary>
    /// Initialises a new instance of the <see cref="IdempotentRequest"/> class.
    /// </summary>
    /// <param name="scope">The operation type's full name.</param>
    /// <param name="caller">The caller's id.</param>
    /// <param name="key">The key the caller sent.</param>
    /// <param name="requestHash">The hash of the request.</param>
    /// <param name="retention">How long the request's record answers a repeat of its key.</param>
    internal IdempotentRequest(string scope, string caller, string key, string requestHash, TimeSpan retention)
    {
        this.Retention = retention;
        this.Scope = scope;
        this.Caller = caller;
        this.Key = key;
        this.RequestHash = requestHash;
    }

    /// <summary>
    /// Gets the operation type's full name, which scopes the key: unlike the operation's name, it is not shared by an
    /// operation of another app using the same store.
    /// </summary>
    public string Scope { get; }

    /// <summary>
    /// Gets the caller's id (<c>IUserAuthorisationContext.Id</c>), which scopes the key.
    /// </summary>
    public string Caller { get; }

    /// <summary>
    /// Gets the key the caller sent.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Gets the lowercase hex SHA-256 of the request.
    /// </summary>
    public string RequestHash { get; }

    /// <summary>
    /// Gets how long the request's record answers a repeat of its key: the operation's <c>RetainForHours</c>, else the
    /// store-wide <c>IdempotencyOptions.Retention</c>.
    /// </summary>
    public TimeSpan Retention { get; }
}
