namespace Blueprint.Model;

/// <summary>
/// Adds an operation's <c>[FromHeader]</c> properties to the request it is sent to a remote Blueprint API with as headers,
/// and its <c>[FromCookie]</c> properties as cookies, each under the name the host binds it by (Symprex/blueprint#120).
/// </summary>
/// <remarks>
/// <para>
/// The source generator implements it, explicitly, on the generated partial of every operation with such a property, and
/// <c>BlueprintHttpClient</c> calls it for any operation that implements it. Every way of sending goes through that one
/// call, a typed client, <c>BlueprintHttpClient&lt;TApp&gt;</c> and a gateway's forward alike, so a forward passes the
/// header an <c>[Expose&lt;TInner&gt;]</c> gateway bound from its own caller on to the inner service.
/// </para>
/// <para>
/// It runs after the call's own customisation (<c>CallOptions.ModifyRequest</c>, a typed client's request modifiers and
/// <c>OnConfigure</c> hook), and a header or cookie that customisation already set is left as it set it, so a hook can
/// still override a value, and one that adds the same header itself sends it once.
/// </para>
/// <para>
/// An operation compiled before this existed does not implement it, and is sent as it was: without these headers.
/// </para>
/// </remarks>
public interface IHttpRequestHeadersBuilder
{
    /// <summary>
    /// Adds the operation's header and cookie properties to <paramref name="request"/>, through
    /// <see cref="HttpRequestHeaderValues"/>.
    /// </summary>
    /// <param name="request">The request the operation is sent with.</param>
    void AddRequestHeaders(HttpRequestMessage request);
}
