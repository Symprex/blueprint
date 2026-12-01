namespace Blueprint.Runtime.Exec;

/// <summary>
/// A request to an operation with a <c>Blueprint.Persistence.IdempotencyKeyAttribute</c> property, as its generated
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
    /// <param name="scope">The operation's name.</param>
    /// <param name="caller">The caller's id.</param>
    /// <param name="key">The key the caller sent.</param>
    /// <param name="requestHash">The hash of the request.</param>
    internal IdempotentRequest(string scope, string caller, string key, string requestHash)
    {
        this.Scope = scope;
        this.Caller = caller;
        this.Key = key;
        this.RequestHash = requestHash;
    }

    /// <summary>
    /// Gets the operation's name, which scopes the key.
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
}
