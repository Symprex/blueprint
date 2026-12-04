using Blueprint.Runtime.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.HttpClient;

/// <summary>
/// Opts a Blueprint client in to sending on the idempotency key of the HTTP request being served (#251).
/// </summary>
public static class ForwardIdempotencyKeyHttpClientBuilderExtensions
{
    /// <summary>
    /// Has the client send the idempotency key of the HTTP request a Blueprint operation is serving on every call it makes
    /// without one, such as a typed client's, derived per call as a forward from the operation's context derives it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A forward that passes its context, <c>ForwardAsync(context, …)</c>, sends the key whether or not its client opted
    /// in. This covers the calls that are not handed the context: the operation serving the request is found through
    /// <see cref="IHttpContextAccessor"/>, as the host sets it in the request's features once a client opts in
    /// (<see cref="BlueprintHttpOptions.ExposeOperationContext"/>).
    /// </para>
    /// <para>
    /// The key is never the caller's own: it is derived from the operation serving the request, the operation the call
    /// carries, the caller's identity, the key and the call's ordinal among that request's calls sharing all of them, so two
    /// calls are never taken for repeats of each other and a retry of the request that makes its calls in the same order
    /// sends the same keys. A key the call already has is kept: one its <see cref="CallOptions.ModifyRequest"/> set, the
    /// operation's own key property, or a forward's. Nothing is sent outside an HTTP request a Blueprint operation serves,
    /// such as from background work or a message handler, when the request sent no key, or when its caller has no identity.
    /// </para>
    /// <para>
    /// The operation found is the request's root operation, so a call made from an operation it executes in-process derives
    /// its key from the root's.
    /// </para>
    /// </remarks>
    /// <param name="builder">The client's builder, such as <c>AddBlueprintClient</c> returns.</param>
    /// <returns><paramref name="builder"/>, for further configuration.</returns>
    public static IHttpClientBuilder ForwardIdempotencyKey(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHttpContextAccessor();
        builder.Services.Configure<BlueprintHttpOptions>(static options => options.ExposeOperationContext = true);

        return builder.AddHttpMessageHandler(static services => new ForwardIdempotencyKeyHandler(services.GetRequiredService<IHttpContextAccessor>()));
    }
}
