using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Blueprint.Http;
using Blueprint.HttpClient.Readers;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.Validation;

namespace Blueprint.HttpClient;

/// <summary>
/// The transport every Blueprint HTTP call goes through. It sends an operation to a remote Blueprint API host with the
/// HTTP method and URL its caller resolved, maps a failure as the remote API reported it, and hands a success response to
/// the <see cref="ResponseReader{T}"/> its caller chose.
/// </summary>
/// <remarks>
/// <para>
/// A generated typed client calls <see cref="SendAsync{TOperation, TResult}"/> with a constant HTTP method, the
/// operation's own request builders and a reader chosen at compile time, so its call looks nothing up.
/// <see cref="BlueprintHttpClient{TApp}"/> resolves the same three from its app's operation descriptors and calls the same
/// primitive, so the two send and read a request identically.
/// </para>
/// <para>
/// An instance holds nothing a call changes, so it is safe to use from many threads at once, as its
/// <see cref="System.Net.Http.HttpClient"/> is.
/// </para>
/// </remarks>
public class BlueprintHttpClient
{
    private const string UpstreamServerErrorDetail = "The remote server returned an internal error response";

    /// <summary>
    /// The problem extension a Blueprint host exposing exception details writes a 5xx's stack trace as.
    /// </summary>
    private const string StackTraceExtensionName = "stackTrace";

    /// <summary>
    /// The problem member naming the occurrence, which can name the remote end's own host.
    /// </summary>
    private const string InstanceMemberName = "instance";

    /// <summary>
    /// The <see cref="ApiOperationContext.Data"/> key under which a context counts its forwards to each operation (#242).
    /// </summary>
    private const string ForwardCountsKey = "Blueprint.HttpClient.ForwardIdempotencyKeyCounts";

    /// <summary>
    /// Guards every context's forward counts: one context may forward in parallel, and shares them, with the rest of its data,
    /// with each context its <see cref="ApiOperationContext.CanExecuteAsync(IOperation, CancellationToken)"/> gives a provider.
    /// </summary>
    private static readonly Lock _forwardCountsGate = new();

    /// <summary>
    /// The options derived from each options instance for each context, so that a transient typed client resolved many times
    /// copies its options once. Keyed weakly, so neither the options nor their derivations outlive their users.
    /// </summary>
    private static readonly ConditionalWeakTable<JsonSerializerOptions, ConditionalWeakTable<JsonSerializerContext, JsonSerializerOptions>> _derivedOptions = new();

    /// <summary>
    /// The options of every transport given none: Blueprint's defaults, one instance so that what is cached by options (the
    /// metadata resolved from them, the options derived from them for a context, a typed client's plan) is made once, and
    /// locked so that no holder of it can change it under the others. Made on first use, so that a process with System.Text.Json's
    /// reflection turned off, whose transports are all given metadata of their own, never makes options that need it.
    /// </summary>
    private static readonly Lazy<JsonSerializerOptions> _defaultJsonOptions = new(CreateDefaultJsonOptions, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly System.Net.Http.HttpClient _httpClient;
    private readonly JsonSerializerOptions _jsonOptions;

    /// <summary>
    /// The options this transport was given, which <see cref="_jsonOptions"/> is made from for a client's transport, and which
    /// <see cref="WithSerializerContext"/> derives from.
    /// </summary>
    private readonly JsonSerializerOptions _givenJsonOptions;

    /// <summary>
    /// The <c>[BlueprintClient]</c> class this is the transport of, which is recorded on every resource it reads; or
    /// <see langword="null"/> for a transport made for no client, which records nothing.
    /// </summary>
    private readonly Type? _client;

    /// <summary>
    /// Initialises a new instance of the <see cref="BlueprintHttpClient"/> class.
    /// </summary>
    /// <param name="httpClient">The configured <see cref="System.Net.Http.HttpClient"/>, whose base address the URLs are relative to.</param>
    /// <param name="jsonOptions">
    /// JSON serialization options; by default Blueprint's standard camelCase options, one read-only instance that every
    /// transport given none shares.
    /// </param>
    public BlueprintHttpClient(System.Net.Http.HttpClient httpClient, JsonSerializerOptions? jsonOptions = null)
        : this(httpClient, jsonOptions, client: null)
    {
    }

    /// <summary>
    /// Initialises a new instance of the <see cref="BlueprintHttpClient"/> class as the transport of a <c>[BlueprintClient]</c>,
    /// which records the links its upstream wrote and the client on each resource it reads where the upstream checked links
    /// (<see cref="ApiResource.UpstreamLinkEvidence"/>).
    /// </summary>
    /// <param name="httpClient">The configured <see cref="System.Net.Http.HttpClient"/>, whose base address the URLs are relative to.</param>
    /// <param name="jsonOptions">JSON serialization options, as the public constructor takes them.</param>
    /// <param name="client">The <c>[BlueprintClient]</c> class, or <see langword="null"/> for a transport of none.</param>
    internal BlueprintHttpClient(System.Net.Http.HttpClient httpClient, JsonSerializerOptions? jsonOptions, Type? client)
    {
        this._httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this._givenJsonOptions = jsonOptions ?? _defaultJsonOptions.Value;
        this._client = client;
        this._jsonOptions = client is null ? this._givenJsonOptions : UpstreamLinkCapture.GetOptions(this._givenJsonOptions);
    }

    /// <summary>
    /// Gets the inner HTTP client the calls are sent with, as legacy's client exposed it (Signature365
    /// <c>Common.Core/Api/BlueprintHttpClient.cs:47-50</c>), so a caller can read or set its default headers.
    /// </summary>
    public System.Net.Http.HttpClient HttpClient => this._httpClient;

    /// <summary>
    /// Gets the JSON options every call reads and writes with, by which a typed client finds the metadata it resolved from
    /// them once. They are read-only once a call has used them or metadata has been resolved from them.
    /// </summary>
    /// <remarks>
    /// The transport of a <c>[BlueprintClient]</c> (<see cref="BlueprintClientTransport.Create{TClient}"/>, or the one
    /// <c>AddBlueprintClient</c> resolves the client with) reads and writes with a copy of the options it was given, made once,
    /// which keeps the rels of the links its upstream wrote on each resource it reads. Where the upstream checked links (the
    /// content it answered and a collection's items) they are recorded with the client, the evidence a gateway's links to the
    /// operations it forwards are gated on. The copy writes exactly as the options it was made from.
    /// </remarks>
    public JsonSerializerOptions JsonOptions => this._jsonOptions;

    /// <summary>
    /// Makes a client that sends with the same <see cref="HttpClient"/> and reads and writes with the metadata of a
    /// serializer context, as well as this client's JSON options, whose converters still apply.
    /// </summary>
    /// <remarks>
    /// The options are derived once for each pair of this client's options instance and the context, then reused, so making
    /// such a client for each resolve of a transient typed client over the same options copies nothing after the first: a
    /// transport given no options shares one default instance, and one given them from DI is given the same instance each time.
    /// Options still open to change are derived afresh each time instead, as what was derived from them would otherwise be
    /// returned after they changed; they are read-only once a serializer call or <see cref="ResolveTypeInfo{T}"/> has used them.
    /// The transport of a <c>[BlueprintClient]</c> makes one for the same client, which still records what it reads
    /// (<see cref="JsonOptions"/>).
    /// </remarks>
    /// <param name="context">The context whose metadata is consulted before the options' own.</param>
    /// <returns>The new client; this client is unchanged.</returns>
    public BlueprintHttpClient WithSerializerContext(JsonSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Derived from the options this transport was given, not from the client's copy of them, which is made again from these.
        return new BlueprintHttpClient(this._httpClient, GetDerivedOptions(this._givenJsonOptions, context), this._client);
    }

    /// <summary>
    /// Resolves the metadata this client's JSON options give a type, for a reader or a request to be given once rather than
    /// to look it up on every call.
    /// </summary>
    /// <remarks>
    /// Options no serializer call has used yet are locked first, as that first use would lock them: until then options without
    /// a resolver of their own (<see cref="JsonSerializerDefaults.Web"/>'s, Blueprint's defaults) resolve no metadata, and
    /// options open to change cache none, so the same type's metadata could not be resolved once.
    /// </remarks>
    /// <typeparam name="T">The type.</typeparam>
    /// <returns>The type's metadata, the one instance the options hold for it.</returns>
    public JsonTypeInfo<T> ResolveTypeInfo<T>()
    {
        if (!this._jsonOptions.IsReadOnly)
        {
            this._jsonOptions.MakeReadOnly(populateMissingResolver: true);
        }

        return (JsonTypeInfo<T>)this._jsonOptions.GetTypeInfo(typeof(T));
    }

    /// <summary>
    /// Sends an operation to the remote API with the given HTTP method and URL, and reads a successful response with
    /// <paramref name="reader"/>. Every Blueprint call is sent by this method.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A GET carries the operation's other properties in its URL, so it has no body; every other method, a DELETE included,
    /// sends the operation as its JSON body, as legacy's client sent them (Signature365 <c>8b40ecc961</c>,
    /// <c>Common.Core/Api/BlueprintHttpClient.cs:79</c>, <c>:88-91</c>) and as the host reads them.
    /// </para>
    /// <para>
    /// <paramref name="options"/>' <see cref="CallOptions.ModifyRequest"/> runs on the built request, then
    /// <paramref name="requestModifier"/>, then <paramref name="credential"/> is applied, so the credential wins over anything
    /// either set, before it is sent.
    /// A request that cannot be sent, or answers late, fails as a <see cref="BlueprintApiException"/>, as does any response
    /// that is not a success; a 422 validation problem fails as a <see cref="ValidationException"/>. A reader only ever reads a success.
    /// </para>
    /// <para>
    /// An <see cref="System.Net.Http.HttpClient"/> that answers at the headers
    /// (<see cref="HttpCompletionOption.ResponseHeadersRead"/>, or a handler that streams) leaves the body to the reader. A
    /// connection that fails during that read fails as the same <c>service_unavailable</c> exception as one that fails while
    /// sending, but <see cref="System.Net.Http.HttpClient.Timeout"/> does not cover the read, so a body that stalls is bounded
    /// only by <paramref name="cancellationToken"/>; such a caller should pass one with a deadline.
    /// </para>
    /// </remarks>
    /// <typeparam name="TOperation">The operation's type.</typeparam>
    /// <typeparam name="TResult">The type <paramref name="reader"/> reads a response as.</typeparam>
    /// <param name="method">The HTTP method.</param>
    /// <param name="url">
    /// The URL, relative to the <see cref="HttpClient"/>'s base address even with a leading <c>/</c>, and with a GET's
    /// query string already appended; <see langword="null"/> when a route placeholder had no value, as an operation's URL
    /// builder returns it, which fails the call before anything is sent.
    /// </param>
    /// <param name="operation">The operation to send.</param>
    /// <param name="operationTypeInfo">
    /// The metadata to write the body with, from this client's JSON options; or <see langword="null"/> to write it as the
    /// operation's run-time type with those options, as an instance of a type derived from <typeparamref name="TOperation"/>
    /// is written whatever this is.
    /// </param>
    /// <param name="reader">The reader of a successful response, chosen for the operation's declared result.</param>
    /// <param name="operationName">The operation's name, which a failure to read the response names.</param>
    /// <param name="options">Optional per-call request customisation.</param>
    /// <param name="requestModifier">
    /// The customisation the caller applies to each of its requests, such as a typed client's <c>WithRequestModifier</c>
    /// modifiers, run after <paramref name="options"/>' own; or <see langword="null"/> for none.
    /// </param>
    /// <param name="credential">The credential to authenticate the request with, applied last; or <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The response, as <paramref name="reader"/> read it.</returns>
    /// <exception cref="BlueprintApiException">The request could not be sent or timed out, or the response was not a success.</exception>
    /// <exception cref="ValidationException">The response was a 422 Unprocessable Entity validation problem.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="url"/> is <see langword="null"/>, or the response could not be read as the declared result.</exception>
    /// <exception cref="ArgumentException">A header property's value has a carriage return, a line feed or a NUL.</exception>
    public Task<TResult> SendAsync<TOperation, TResult>(
        HttpMethod method,
        string? url,
        TOperation operation,
        JsonTypeInfo<TOperation>? operationTypeInfo,
        ResponseReader<TResult> reader,
        string operationName,
        CallOptions? options,
        Action<HttpRequestMessage>? requestModifier = null,
        IUpstreamCredential? credential = null,
        CancellationToken cancellationToken = default)
        where TOperation : class, IOperation
    {
        return this.SendCoreAsync(method, url, operation, operationTypeInfo, reader, operationName, options, requestModifier, credential, forwardedKey: null, cancellationToken);
    }

    // SendAsync, plus the idempotency key step of a forward that passes its context (#242, #253): given the key the inner
    // operation's own key property carries, or null for none, forwardedKey gives the key to send, or null for none. It runs
    // once the request has its headers and before the credential is applied, which may complete out of order with another
    // forward's, so the forward's ordinal follows the order the forwards were made in.
    private async Task<TResult> SendCoreAsync<TOperation, TResult>(
        HttpMethod method,
        string? url,
        TOperation operation,
        JsonTypeInfo<TOperation>? operationTypeInfo,
        ResponseReader<TResult> reader,
        string operationName,
        CallOptions? options,
        Action<HttpRequestMessage>? requestModifier,
        IUpstreamCredential? credential,
        Func<string?, string?>? forwardedKey,
        CancellationToken cancellationToken)
        where TOperation : class, IOperation
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(operationName);

        using var request = this.CreateRequestWithoutHeaders(method, url, operation, operationTypeInfo);
        options?.ModifyRequest?.Invoke(request);
        requestModifier?.Invoke(request);

        // A key the call set before the operation's headers were added is the call's own, which a forward sends as it is.
        var keySetByCall = request.Headers.Contains(ForwardIdempotencyKeyHandler.IdempotencyKeyHeader);

        // After the call's own customisation, which keeps any header or cookie it set: a hook that adds the operation's
        // header itself sends it once, and can override the property's value (#120).
        AddOperationHeaders(request, operation);

        if (forwardedKey is not null)
        {
            DecideForwardedIdempotencyKey(request, keySetByCall, forwardedKey);
        }

        if (credential is not null)
        {
            await credential.ApplyAsync(request, cancellationToken).ConfigureAwait(false);
        }

        TagRequestAuthorization(request);

        HttpResponseMessage? response = null;

        try
        {
            // A reader that takes the response (a forward's ProxyResult) is handed it at its headers, to stream its body.
            // Every other call is sent exactly as before, leaving the body to the client's own handling.
            response = reader.TakesResponse
                ? await this._httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false)
                : await this._httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var context = new ResponseReadContext(request, response, operationName, this._jsonOptions);

            if (!response.IsSuccessStatusCode)
            {
                using var failureRead = this.BoundFailureRead(cancellationToken);

                try
                {
                    // Only a forward's reader claims a failure (a declared NotFoundResult the host wrote); any other is mapped.
                    var (claimed, value) = await reader.ReadFailureAsync(context, failureRead.Token).ConfigureAwait(false);

                    if (claimed)
                    {
                        return value;
                    }

                    await this.EnsureSuccessOrThrowAsync(request, response, failureRead.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException e) when (failureRead.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw CreateTimeoutException(e);
                }
            }

            var result = await reader.ReadAsync(context, cancellationToken).ConfigureAwait(false);

            if (this._client is not null)
            {
                UpstreamLinkCapture.Commit(result, response.StatusCode, this._client);
            }

            if (reader.TakesResponse)
            {
                // The result owns it now, and disposes it once its body is written.
                response = null;
            }

            return result;
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException)
        {
            throw CreateTimeoutException(e);
        }
        catch (HttpRequestException e)
        {
            throw CreateUnreachableException(e);
        }
        catch (IOException e)
        {
            // A body the send did not buffer fails as the connection's own HttpIOException, which only a buffering send
            // wraps in an HttpRequestException.
            throw CreateUnreachableException(e);
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>
    /// Builds the request <see cref="SendAsync{TOperation, TResult}"/> sends for an operation, without sending it, so a
    /// caller can adjust it and send it with <see cref="SendRawAsync"/>.
    /// </summary>
    /// <remarks>
    /// A GET carries the operation's other properties in its URL, so it has no body; every other method sends the body an
    /// <see cref="IHttpRequestBodyBuilder"/> operation builds (a stream or a multipart form), or else the operation as its
    /// JSON body, written with this client's JSON options.
    /// <para>
    /// It carries the operation's <c>[FromHeader]</c> properties as headers and its <c>[FromCookie]</c> properties in one
    /// <c>Cookie</c> header (<see cref="IHttpRequestHeadersBuilder"/>). A caller that adjusts the request replaces one with
    /// <c>Headers.Remove</c> before adding its own; <see cref="SendAsync{TOperation, TResult}"/> instead adds them after its
    /// customisation, keeping what that set.
    /// </para>
    /// </remarks>
    /// <typeparam name="TOperation">The operation's type.</typeparam>
    /// <param name="method">The HTTP method.</param>
    /// <param name="url">
    /// The URL, relative to the <see cref="HttpClient"/>'s base address even with a leading <c>/</c>, and with a GET's
    /// query string already appended, as an operation's URL builder returns it.
    /// </param>
    /// <param name="operation">The operation to send.</param>
    /// <param name="operationTypeInfo">
    /// The metadata to write the body with, from this client's JSON options; or <see langword="null"/> to write it as the
    /// operation's run-time type.
    /// </param>
    /// <returns>The request, which the caller owns.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="url"/> is <see langword="null"/>: a route placeholder had no value.</exception>
    /// <exception cref="ArgumentException">A header property's value has a carriage return, a line feed or a NUL; the request is disposed.</exception>
    public HttpRequestMessage CreateRequest<TOperation>(HttpMethod method, string? url, TOperation operation, JsonTypeInfo<TOperation>? operationTypeInfo = null)
        where TOperation : class, IOperation
    {
        var request = this.CreateRequestWithoutHeaders(method, url, operation, operationTypeInfo);

        try
        {
            AddOperationHeaders(request, operation);
        }
        catch
        {
            // The caller never receives the request to dispose of, so its content (a stream or form the operation built)
            // is disposed here.
            request.Dispose();
            throw;
        }

        return request;
    }

    /// <summary>
    /// Adds the operation's <c>[FromHeader]</c> and <c>[FromCookie]</c> properties to the request, when its generated partial
    /// implements <see cref="IHttpRequestHeadersBuilder"/>; a header or cookie the request already has is kept.
    /// </summary>
    // Marks the request's key as decided by its forward, so a client's ForwardIdempotencyKeyHandler adds none of its own, and
    // keeps a key the call set; otherwise replaces whatever the inner operation's key property put in the header with the
    // key forwardedKey gives for it, or with none.
    private static void DecideForwardedIdempotencyKey(HttpRequestMessage request, bool keySetByCall, Func<string?, string?> forwardedKey)
    {
        request.Options.Set(ForwardIdempotencyKeyHandler.DecidedByForward, true);

        if (keySetByCall)
        {
            return;
        }

        var header = ForwardIdempotencyKeyHandler.IdempotencyKeyHeader;
        var propertyKey = request.Headers.NonValidated.TryGetValues(header, out var values) ? values.ToString() : null;
        var key = forwardedKey(propertyKey);

        request.Headers.Remove(header);

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(header, key);
        }
    }

    private static void AddOperationHeaders(HttpRequestMessage request, IOperation operation)
    {
        if (operation is IHttpRequestHeadersBuilder headersBuilder)
        {
            headersBuilder.AddRequestHeaders(request);
        }
    }

    private HttpRequestMessage CreateRequestWithoutHeaders<TOperation>(HttpMethod method, string? url, TOperation operation, JsonTypeInfo<TOperation>? operationTypeInfo)
        where TOperation : class, IOperation
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(operation);

        if (url is null)
        {
            throw new InvalidOperationException(
                $"Compiled URL builder returned null for '{operation.GetType().FullName}'. " +
                $"A required route parameter is likely null.");
        }

        // Strip the leading '/' so the URL is treated as relative to the HttpClient's BaseAddress.
        // Without this, HttpClient treats "/templates" as an absolute path from the host root,
        // discarding the BaseAddress path component (e.g. "http://host/api/" → "http://host/templates").
        if (url.Length > 0 && url[0] == '/')
        {
            url = url[1..];
        }

        var request = new HttpRequestMessage(method, url);
        request.Options.Set(BlueprintRequestOptions.Operation, operation);

        if (method != HttpMethod.Get)
        {
            // An operation whose host reads a stream or a multipart body builds that body itself (#71), streaming what it holds.
            // The declared type's metadata writes none of a derived type's own members, so an instance of one is written as its
            // run-time type, as an operation without metadata is.
            request.Content = operation is IHttpRequestBodyBuilder bodyBuilder && bodyBuilder.BuildRequestBody() is { } body
                ? body
                : operationTypeInfo is not null && operation.GetType() == typeof(TOperation)
                    ? JsonContent.Create(operation, operationTypeInfo)
                    : JsonContent.Create(operation, operation.GetType(), options: this._jsonOptions);
        }

        return request;
    }

    /// <summary>
    /// Sends a request and returns the response as soon as its headers arrive
    /// (<see cref="HttpCompletionOption.ResponseHeadersRead"/>), its body unread, for a caller that streams the body on, such
    /// as into a <see cref="ProxyResult"/>.
    /// </summary>
    /// <remarks>
    /// A failure is mapped as <see cref="SendAsync{TOperation, TResult}"/> maps one, so a response that is not a success is
    /// read, disposed and thrown as the upstream problem rather than streamed. <see cref="System.Net.Http.HttpClient.Timeout"/>
    /// covers the wait for the headers only. A failure's body is read within a further
    /// <see cref="System.Net.Http.HttpClient.Timeout"/>, and one that does not arrive in time is thrown as a timeout; a
    /// success's body is bounded only by whatever token its reader passes.
    /// </remarks>
    /// <param name="request">The request, such as one <see cref="CreateRequest{TOperation}"/> built. The caller still owns it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The success response, which the caller owns and must dispose.</returns>
    /// <exception cref="BlueprintApiException">The request could not be sent or timed out, or the response was not a success.</exception>
    /// <exception cref="ValidationException">The response was a 422 Unprocessable Entity validation problem.</exception>
    public async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        TagRequestAuthorization(request);

        HttpResponseMessage? response = null;

        try
        {
            response = await this._httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                using var failureRead = this.BoundFailureRead(cancellationToken);

                try
                {
                    await this.EnsureSuccessOrThrowAsync(request, response, failureRead.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException e) when (failureRead.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw CreateTimeoutException(e);
                }
            }

            var success = response;
            response = null;

            return success;
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException)
        {
            throw CreateTimeoutException(e);
        }
        catch (HttpRequestException e)
        {
            throw CreateUnreachableException(e);
        }
        catch (IOException e)
        {
            throw CreateUnreachableException(e);
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>
    /// Forwards an inner operation to the remote Blueprint API that owns it, as a gateway's handler does, and reads the upstream
    /// outcome as the result the caller declares.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The operation is sent with its own generated request builders, through <see cref="IHttpRequestBuilder{TSelf}"/>: the
    /// HTTP method and URL a generated typed client of it sends, with no app, descriptor or lookup. A GET carries its other
    /// properties in its query string; any other method sends the operation as its JSON body.
    /// </para>
    /// <para>
    /// <typeparamref name="TResult"/> is the type the response is read as: the inner operation's declared result, or a
    /// <see cref="Results{T1, T2}"/> of it, read exactly as a typed client reads it. When it is a <see cref="Results{T1, T2}"/>
    /// with a <see cref="Blueprint.Runtime.Exec.NotFoundResult{T}"/> member, an upstream 404 the host wrote as that result (its
    /// content, as JSON) becomes that member. Every other failure, a 404 problem document included, escapes as the
    /// <see cref="BlueprintApiException"/> (or the <see cref="ValidationException"/> of a 422) <see cref="SendAsync{TOperation, TResult}"/>
    /// raises, so a gateway answers the upstream problem unchanged.
    /// </para>
    /// <para>
    /// The two are told apart by content type: a host writes a <see cref="Blueprint.Runtime.Exec.NotFoundResult{T}"/> as
    /// <c>application/json</c> and a problem as <c>application/problem+json</c>. A forward asks for its errors as
    /// <c>Accept: application/problem+json</c>, so a host with <c>NegotiateErrorContentType</c> on, which otherwise writes a
    /// problem as <c>application/json</c> to a request with no <c>Accept</c>, still writes it as a problem. It replaces any
    /// <c>Accept</c> the caller sets through <see cref="CallOptions.ModifyRequest"/>, which would otherwise let a negotiating
    /// host's 404 problem be read as the not-found member.
    /// </para>
    /// <para>
    /// When <typeparamref name="TResult"/> is <see cref="ProxyResult"/>, the upstream response is returned at its headers,
    /// its body unread, inside a <see cref="ProxyResult"/> that streams it to the gateway's caller and disposes it once
    /// written. This is how an inner operation returning a stream or file result is forwarded, never buffered. A failure is
    /// still mapped before anything is streamed.
    /// </para>
    /// <para>
    /// A forwarded resource arrives without the inner service's <c>$links</c>: <see cref="ApiResource.Links"/> is get-only and
    /// never read from JSON, and a gateway generates its own from its own routes. Through the transport of a
    /// <c>[BlueprintClient]</c>, each resource read where the inner service checked links (the content it answered and a
    /// collection's items) records the rels of the <c>$links</c> it wrote on it and the client (<see cref="JsonOptions"/>),
    /// never their hrefs.
    /// </para>
    /// </remarks>
    /// <typeparam name="TInner">The inner operation's type, exactly: a forward sends a fresh instance of it and nothing else.</typeparam>
    /// <typeparam name="TResult">The type the response is read as.</typeparam>
    /// <param name="inner">
    /// The inner operation to send, constructed for this forward. An instance of a type derived from
    /// <typeparamref name="TInner"/>, such as the gateway's own operation, is refused, as it would be written as its run-time
    /// type with every property of its own.
    /// </param>
    /// <param name="options">Optional per-call request customisation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The upstream outcome, as <typeparamref name="TResult"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="inner"/> is an instance of a type derived from <typeparamref name="TInner"/>.</exception>
    /// <exception cref="BlueprintApiException">The request could not be sent or timed out, or the response was a failure no declared member claims.</exception>
    /// <exception cref="ValidationException">The response was a 422 Unprocessable Entity validation problem.</exception>
    /// <exception cref="InvalidOperationException">A route placeholder has no value, or the response could not be read as <typeparamref name="TResult"/>.</exception>
    public Task<TResult> ForwardAsync<TInner, TResult>(TInner inner, CallOptions? options = null, CancellationToken cancellationToken = default)
        where TInner : class, IOperation, IHttpRequestBuilder<TInner>
    {
        return this.ForwardCoreAsync<TInner, TResult>(inner, options, credential: null, forwardedKey: null, cancellationToken);
    }

    /// <summary>
    /// Forwards an inner operation for the gateway operation <paramref name="context"/> serves, authenticated and with its
    /// upstream failures translated as that operation declares, and reads the upstream outcome as the result the caller
    /// declares.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sends and reads exactly as <see cref="ForwardAsync{TInner, TResult}(TInner, CallOptions, CancellationToken)"/> does,
    /// and in addition (D7, D8):
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// <description>
    /// <b>Credential.</b> The request is authenticated, last, with the caller's own <c>Authorization</c> header
    /// (<see cref="CallerAuthorizationCredential"/>), or, when the gateway operation carries an
    /// <see cref="UpstreamCredentialAttribute"/>, with the credential its <see cref="IUpstreamCredentialStrategy"/>, resolved from
    /// <see cref="ApiOperationContext.ServiceProvider"/>, creates for this forward.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <b>Error translation.</b> A <see cref="BlueprintApiException"/> whose problem type a <see cref="TranslateErrorAttribute"/>
    /// on the gateway operation, or else on its app, names is raised as that attribute's local
    /// <see cref="ApiExceptionFactory"/> problem, with the upstream problem's detail and the upstream failure as its inner
    /// exception. Every other failure escapes unchanged.
    /// </description>
    /// </item>
    /// </list>
    /// <para>
    /// The gateway operation's attributes are read the first time it forwards, and cached.
    /// </para>
    /// </remarks>
    /// <typeparam name="TInner">The inner operation's type, exactly: a forward sends a fresh instance of it and nothing else.</typeparam>
    /// <typeparam name="TResult">The type the response is read as.</typeparam>
    /// <param name="context">The gateway operation being served, whose caller and attributes the forward uses.</param>
    /// <param name="inner">The inner operation to send, constructed for this forward.</param>
    /// <param name="options">Optional per-call request customisation, applied before the credential.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The upstream outcome, as <typeparamref name="TResult"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="inner"/> is an instance of a type derived from <typeparamref name="TInner"/>.</exception>
    /// <exception cref="ApiException">The upstream failed with a problem type the gateway operation or its app translates.</exception>
    /// <exception cref="BlueprintApiException">The request could not be sent or timed out, or the response was a failure no declared member claims and nothing translates.</exception>
    /// <exception cref="ValidationException">The response was a 422 Unprocessable Entity validation problem.</exception>
    /// <exception cref="InvalidOperationException">
    /// The gateway operation's credential strategy is not registered, or its attributes are invalid; a route placeholder has
    /// no value; or the response could not be read as <typeparamref name="TResult"/>.
    /// </exception>
    public async Task<TResult> ForwardAsync<TInner, TResult>(
        ApiOperationContext context,
        TInner inner,
        CallOptions? options = null,
        CancellationToken cancellationToken = default)
        where TInner : class, IOperation, IHttpRequestBuilder<TInner>
    {
        ArgumentNullException.ThrowIfNull(context);

        var policy = UpstreamForwardPolicy.For(context.Descriptor.OperationType, context.App.GetType());

        try
        {
            return await this.ForwardAsync<TInner, TResult>(context, inner, CreateForwardCredential(context, inner, policy), options, cancellationToken).ConfigureAwait(false);
        }
        catch (BlueprintApiException e) when (policy.FindTranslation(e.Type) is { } factory)
        {
            throw e.Detail is null ? factory.Create(e) : factory.Create(e, e.Detail);
        }
    }

    /// <summary>
    /// Forwards <paramref name="inner"/> from <paramref name="context"/> authenticated with <paramref name="credential"/>, as
    /// <see cref="ForwardAsync{TInner, TResult}(ApiOperationContext, TInner, CallOptions, CancellationToken)"/> does with the
    /// credential its policy chooses, deciding the idempotency key as it describes.
    /// </summary>
    /// <typeparam name="TInner">The inner operation's type, exactly.</typeparam>
    /// <typeparam name="TResult">The type the response is read as.</typeparam>
    /// <param name="context">The operation being served.</param>
    /// <param name="inner">The inner operation to send.</param>
    /// <param name="credential">The credential to apply last.</param>
    /// <param name="options">Optional per-call request customisation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The upstream outcome.</returns>
    internal Task<TResult> ForwardAsync<TInner, TResult>(
        ApiOperationContext context,
        TInner inner,
        IUpstreamCredential credential,
        CallOptions? options,
        CancellationToken cancellationToken)
        where TInner : class, IOperation, IHttpRequestBuilder<TInner>
    {
        // A caller with no identity is told apart from another by nothing but its key, so it forwards none: the key its
        // request sent and the one the inner operation's own key property carries are both left off, and only one the
        // call's ModifyRequest sets is sent, as a declared key refuses a request with no caller id. A caller with one has
        // the key the inner operation's key property carries, else its request's, sent derived (#253).
        Func<string?, string?> forwardedKey = GetForwardingCaller(context).Length == 0
            ? static _ => null
            : propertyKey => GetForwardedIdempotencyKey(context, typeof(TInner), propertyKey ?? PipelineHelpers.GetRequestIdempotencyKey(context));

        return this.ForwardCoreAsync<TInner, TResult>(inner, options, credential, forwardedKey, cancellationToken);
    }

    /// <summary>
    /// Asks a forward's errors to be written as <c>application/problem+json</c>, replacing any <c>Accept</c> the caller set; see
    /// <see cref="ForwardAsync{TInner, TResult}(TInner, CallOptions, CancellationToken)"/>. A Blueprint host reads <c>Accept</c> for nothing but an error's content
    /// type, so a success is written as it would be without it, and a caller's own <c>Accept</c> could only make a thrown 404
    /// look like a not-found result.
    /// </summary>
    /// <param name="request">The forward's request, after <see cref="CallOptions.ModifyRequest"/> has run.</param>
    private static void AcceptProblemJson(HttpRequestMessage request)
    {
        request.Headers.Accept.Clear();
        request.Headers.TryAddWithoutValidation("Accept", "application/problem+json");
    }

    /// <summary>
    /// Describes the resource a request asked for by its path, never its host.
    /// </summary>
    /// <param name="request">The request, whose URI the client has made absolute once sent.</param>
    /// <returns>The path and query, or the URI as given when it is not absolute.</returns>
    internal static string DescribeRequestedResource(HttpRequestMessage request)
    {
        return request.RequestUri switch
        {
            { IsAbsoluteUri: true } uri => uri.PathAndQuery,
            { } uri => uri.OriginalString,
            null => "the requested resource",
        };
    }

    /// <summary>
    /// The idempotency key a forward from <paramref name="context"/> sends on for the key its caller sent
    /// (#242): the context's own, else its request's <c>Idempotency-Key</c> header. It is added as the request's
    /// <c>Idempotency-Key</c> before the credential is applied, after the call's <see cref="CallOptions.ModifyRequest"/> and the inner
    /// operation's own headers, unless the call already set one. So a gateway carries the key an inner app's app-wide
    /// idempotency reads with no property to copy it through, and an inner operation that does not read it is unaffected.
    /// A key the inner operation's own key property carries, as an <c>[Expose]</c> gateway or an
    /// <c>[IdempotencyKey(Forwarded = true)]</c> property copies the caller's, is sent in its place, derived the same way
    /// (#253): a forward may authenticate every caller as one service identity, so a raw key would let two callers who chose
    /// it share the inner app's record.
    /// </summary>
    /// <remarks>
    /// An inner app scopes a key to the operation and the caller, so a second forward to the same operation from one context
    /// would be taken for a repeat of the first. Every forward therefore sends a key of its own: the lowercase SHA-256 hex of
    /// the full names of the operation forwarding (a key is scoped to the operation it was sent to, so a caller may send one
    /// key to two) and of the operation forwarded to, the caller's id (a forward may authenticate as the gateway, so the
    /// inner app could scope every caller's key to one identity; it is the user context's id, else the name identifier or
    /// <c>sub</c> claim of the context's principal, with its issuer) and the caller's key, each length-prefixed (the key unquoted), and the forward's ordinal among
    /// this context's forwards to the operation under that key. No two of those encodings are alike, so a forward's key is
    /// never another forward's, whatever operation either is to, nor one a forward one hop on derives, and it is 64
    /// characters whatever the caller's length. A retry of the caller's request that forwards in the same order sends the
    /// same keys again. A key the inner app would refuse, one <see cref="Blueprint.Idempotency.IdempotencyKey.TryParse(string?, out Blueprint.Idempotency.IdempotencyKey)"/> refuses, is sent on as it came, for
    /// the inner app to refuse with its 400. A caller with no identity is given no key, as callers told apart by nothing but
    /// their keys could be given each other's responses. The forwards are counted in the context's data, which forwards running in
    /// parallel share, so the count is taken under one lock.
    /// </remarks>
    /// <param name="context">The operation being served.</param>
    /// <param name="innerType">The type of the operation being forwarded.</param>
    /// <returns>The key to send, or <see langword="null"/> when the caller sent none or has no identity.</returns>
    internal static string? GetForwardedIdempotencyKey(ApiOperationContext context, Type innerType)
    {
        return GetForwardedIdempotencyKey(context, innerType, PipelineHelpers.GetRequestIdempotencyKey(context));
    }

    /// <summary>
    /// The key a forward from <paramref name="context"/> sends for <paramref name="sent"/>, derived as
    /// <see cref="GetForwardedIdempotencyKey(ApiOperationContext, Type)"/> describes: the caller's key, or the one the inner
    /// operation's own key property carries (#253).
    /// </summary>
    /// <param name="context">The operation being served.</param>
    /// <param name="innerType">The type of the operation being forwarded.</param>
    /// <param name="sent">The key to derive from, quoted or bare, or <see langword="null"/> for none.</param>
    /// <returns>The key to send, or <see langword="null"/> when there is no key or the caller has no identity.</returns>
    internal static string? GetForwardedIdempotencyKey(ApiOperationContext context, Type innerType, string? sent)
    {
        var caller = GetForwardingCaller(context);

        if (caller.Length == 0 || PipelineHelpers.UnquoteIdempotencyKey(sent) is not { Length: > 0 })
        {
            return null;
        }

        // A key the inner app would refuse is sent on as it came, for it to refuse with its 400, not made a valid one: the
        // same check the inner app's binding makes.
        if (!Blueprint.Idempotency.IdempotencyKey.TryParse(sent, out var parsed))
        {
            return sent;
        }

        var key = parsed.Value;

        var source = context.Descriptor.OperationType.FullName ?? context.Descriptor.OperationType.Name;
        var operation = innerType.FullName ?? innerType.Name;

        // Everything the key is derived from but the ordinal, which counts the forwards that share all of it.
        var identity = $"{source.Length}:{source}:{operation.Length}:{operation}:{caller.Length}:{caller}:{key.Length}:{key}";
        var forward = CountForward(context, identity);
        var derived = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"blueprint-forward:{identity}:{forward}")));

        return derived;
    }

    // Who the forward is for: the user context's id, else the id of the context's principal (the HTTP request's user, which the
    // host copies in, so a forward running in parallel with others never reads the HTTP context), as a gateway or an
    // in-process caller may be authenticated without a user context, else empty, when callers are told apart only by their keys.
    // A subject is scoped by its claim's issuer, as a host trusting more than one issuer may be given one subject by two.
    // Never the credential itself, which can change between a request and its retry.
    private static string GetForwardingCaller(ApiOperationContext context)
    {
        if (context.UserAuthorisationContext is { IsAnonymous: false, Id: { Length: > 0 } id })
        {
            return "user:" + id;
        }

        return context.UserPrincipal is { Identity.IsAuthenticated: true } principal
            && (principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier) ?? principal.FindFirst("sub")) is { Value: { Length: > 0 } subject } claim
            ? $"principal:{claim.Issuer.Length}:{claim.Issuer}:{subject}"
            : string.Empty;
    }

    // How many forwards sharing the identity, everything their key is derived from but the ordinal, the context has made,
    // this one included. Counting by all of it, the forwarding operation included, keeps the forwards of a context
    // CanExecuteAsync gave a provider, which shares the asking one's data, from numbering the asking one's, so a retry that
    // makes them in another order sends the same keys. Forwards may run in parallel, so every count is taken under the one lock.
    private static int CountForward(ApiOperationContext context, string identity)
    {
        lock (_forwardCountsGate)
        {
            if (!context.Data.TryGetValue(ForwardCountsKey, out var existing))
            {
                existing = new Dictionary<string, int>(StringComparer.Ordinal);
                context.Data[ForwardCountsKey] = existing;
            }

            var counts = (Dictionary<string, int>)existing;
            var count = counts.GetValueOrDefault(identity) + 1;
            counts[identity] = count;

            return count;
        }
    }

    /// <summary>
    /// Creates the credential a forward from the gateway operation <paramref name="context"/> serves authenticates with.
    /// </summary>
    /// <param name="context">The gateway operation being served.</param>
    /// <param name="inner">The inner operation being forwarded, which a strategy reads its arguments from.</param>
    /// <param name="policy">The operation's forward policy.</param>
    /// <returns>The strategy's credential when the operation selects one; otherwise the caller's own.</returns>
    private static IUpstreamCredential CreateForwardCredential(ApiOperationContext context, IOperation inner, UpstreamForwardPolicy policy)
    {
        if (policy.CredentialAttribute is not { } attribute)
        {
            return CallerAuthorizationCredential.FromContext(context);
        }

        var strategy = context.ServiceProvider.GetService(attribute.CredentialType) as IUpstreamCredentialStrategy
            ?? throw new InvalidOperationException(
                $"{context.Descriptor.OperationType.Name} forwards with the upstream credential strategy {attribute.CredentialType.Name}, which is not registered in the request's services as an {nameof(IUpstreamCredentialStrategy)}. Register it, for example with services.AddSingleton<{attribute.CredentialType.Name}>().");

        return strategy.CreateCredential(context, inner, attribute);
    }

    /// <summary>
    /// The failure of a request that did not answer within the client's timeout.
    /// </summary>
    /// <remarks>
    /// RequestTimeout, not GatewayTimeout: reverse proxies such as Cloudflare replace a 504 with an HTML page of their own.
    /// </remarks>
    /// <param name="exception">The cancellation the timeout raised.</param>
    /// <returns>The exception to throw.</returns>
    private static BlueprintApiException CreateTimeoutException(OperationCanceledException exception)
    {
        return new BlueprintApiException(
            new BlueprintApiException.ApiProblem(
                "Timed out waiting for service response",
                "service_timeout",
                exception.Message,
                (int)HttpStatusCode.RequestTimeout),
            HttpStatusCode.RequestTimeout,
            responseBody: null,
            innerException: null);
    }

    /// <summary>
    /// The failure of a request that reached no server. Its message, which names the host, is kept to the inner exception.
    /// </summary>
    /// <remarks>
    /// InternalServerError, not BadGateway, for the same reverse-proxy reason as <see cref="CreateTimeoutException"/>.
    /// </remarks>
    /// <param name="exception">
    /// The failure the handler raised: an <see cref="HttpRequestException"/>, or the <see cref="IOException"/> a body read
    /// raises when the send did not buffer the body.
    /// </param>
    /// <returns>The exception to throw.</returns>
    private static BlueprintApiException CreateUnreachableException(Exception exception)
    {
        return new BlueprintApiException(
            new BlueprintApiException.ApiProblem(
                "The remote server did not respond",
                "service_unavailable",
                "The remote server did not respond",
                (int)HttpStatusCode.InternalServerError),
            HttpStatusCode.InternalServerError,
            responseBody: null,
            innerException: exception);
    }

    private static string? ReadProblemString(JsonProperty member)
    {
        return member.Value.ValueKind switch
        {
            JsonValueKind.String => member.Value.GetString(),
            JsonValueKind.Null => null,
            _ => throw new JsonException($"The problem's {member.Name} is not a string: {member.Value.GetRawText()}"),
        };
    }

    /// <summary>
    /// An extension value as legacy's <c>ProblemDetailsJsonConverter</c> read it: a string as a string, a number as a
    /// <see cref="double"/>, true and false as a <see cref="bool"/>, null as <see langword="null"/>, and anything else as the
    /// <see cref="JsonElement"/> <c>JsonSerializer.Deserialize(object)</c> gives.
    /// </summary>
    private static object? ToLegacyExtensionValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => value.Clone(),
        };
    }

    private static JsonSerializerOptions CreateDefaultJsonOptions()
    {
        var options = BlueprintJsonOptions.CreateDefaultOptions();
        options.MakeReadOnly(populateMissingResolver: true);

        return options;
    }

    private static JsonSerializerOptions GetDerivedOptions(JsonSerializerOptions options, JsonSerializerContext context)
    {
        if (!options.IsReadOnly)
        {
            // Not cached, as the options can still change, and what is derived from them is a copy of how they are now.
            return DeriveOptions(options, context);
        }

        var derivations = _derivedOptions.GetOrCreateValue(options);

        return derivations.TryGetValue(context, out var derived)
            ? derived
            : derivations.GetValue(context, key => DeriveOptions(options, key));
    }

    private static JsonSerializerOptions DeriveOptions(JsonSerializerOptions options, JsonSerializerContext context)
    {
        // A copy, so the caller's options are neither locked by use nor changed.
        var derived = new JsonSerializerOptions(options);
        var hadResolver = derived.TypeInfoResolver is not null;

        // A context that is the options' own resolver is already the only thing consulted, and cannot be put in front of itself.
        // One in their chain is moved to the front of the copy's, so that it is consulted before a reflection resolver ahead of it.
        if (!ReferenceEquals(derived.TypeInfoResolver, context))
        {
            derived.TypeInfoResolverChain.Remove(context);
            derived.TypeInfoResolverChain.Insert(0, context);
        }

        if (!hadResolver)
        {
            // Options that had no resolver read through reflection; the context ahead of it must not take that away from the
            // types it does not cover.
            derived.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        }

        // Locked, as the options a call uses are: options still open to change resolve their metadata afresh on each ask, and
        // these are shared.
        derived.MakeReadOnly();

        return derived;
    }

    /// <summary>
    /// Sends a forward of <paramref name="inner"/> through its own request builders, authenticated with
    /// <paramref name="credential"/>, and reads the outcome with the forward readers.
    /// </summary>
    /// <typeparam name="TInner">The inner operation's type, exactly.</typeparam>
    /// <typeparam name="TResult">The type the response is read as.</typeparam>
    /// <param name="inner">The inner operation to send.</param>
    /// <param name="options">Optional per-call request customisation.</param>
    /// <param name="credential">The credential to apply last, or <see langword="null"/> for none.</param>
    /// <param name="forwardedKey">
    /// The idempotency key step of a forward that passes its context, or <see langword="null"/> for none; see
    /// <c>SendCoreAsync</c>.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The upstream outcome.</returns>
    private Task<TResult> ForwardCoreAsync<TInner, TResult>(TInner inner, CallOptions? options, IUpstreamCredential? credential, Func<string?, string?>? forwardedKey, CancellationToken cancellationToken)
        where TInner : class, IOperation, IHttpRequestBuilder<TInner>
    {
        ArgumentNullException.ThrowIfNull(inner);

        if (inner.GetType() != typeof(TInner))
        {
            throw new ArgumentException(
                $"A forward sends a fresh {typeof(TInner).Name} and nothing else, but was given a {inner.GetType().Name}, which would be sent with every property of its own. Construct a new {typeof(TInner).Name} from it.",
                nameof(inner));
        }

        return this.SendCoreAsync(
            TInner.GetHttpMethod(),
            TInner.BuildRequestUrl(inner),
            inner,
            operationTypeInfo: null,
            ForwardResponseReaders.For<TResult>(),
            typeof(TInner).Name,
            options,
            AcceptProblemJson,
            credential,
            forwardedKey,
            cancellationToken);
    }

    /// <summary>
    /// Records the <c>Authorization</c> header the request itself carries as <see cref="BlueprintRequestOptions.RequestAuthorization"/>.
    /// It must run before the request is handed to the <see cref="System.Net.Http.HttpClient"/>, which merges its default
    /// headers in, after which no handler can tell the two apart.
    /// </summary>
    private static void TagRequestAuthorization(HttpRequestMessage request)
    {
        if (request.Headers.Authorization is { } requestAuthorization)
        {
            request.Options.Set(BlueprintRequestOptions.RequestAuthorization, requestAuthorization);
        }
    }

    /// <summary>
    /// The token a failure's body is read with: the caller's, and the client's <see cref="System.Net.Http.HttpClient.Timeout"/>
    /// from now. A streamed send returns at the headers, outside that timeout, so an upstream that sent a failure's headers
    /// and stalled would otherwise be waited on for as long as the caller's token allows. A buffered send has read the body
    /// already, so the bound costs it nothing.
    /// </summary>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The source of the bounded token, which the caller disposes.</returns>
    private CancellationTokenSource BoundFailureRead(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        if (this._httpClient.Timeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(this._httpClient.Timeout);
        }

        return source;
    }

    private async Task EnsureSuccessOrThrowAsync(
        HttpRequestMessage request,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        // 422 Unprocessable Entity → ValidationException with field errors, unless it is a problem of its own
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity && !this.IsPlainProblem(body))
        {
            throw this.ParseValidationException(response, body);
        }

        throw this.CreateErrorResponseException(request, response, body);
    }

    /// <summary>
    /// The failure of a request the remote API answered with an error status other than 422.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Problem details are carried through, except that a 5xx response's detail is replaced, and kept to the inner
    /// exception, and the <c>stackTrace</c> extension (in any casing) of a 5xx response, or of a problem whose own status is
    /// 5xx, dropped, because they describe the remote end's
    /// internals; and the <c>instance</c> member is never carried, as legacy's client carried it at no status (written in
    /// another casing it is an extension, as it was to legacy, dropped from a 5xx with the stack trace). A body that is not JSON
    /// maps to <c>not_found</c> for a 404 (naming the path, never the host) and to <c>invalid_json</c> otherwise.
    /// </para>
    /// <para>
    /// A problem without a status has status 0, as legacy's had; the response's own status is still the exception's
    /// <see cref="BlueprintApiException.StatusCode"/>. Extensions are keyed case-insensitively and read as legacy read them.
    /// </para>
    /// </remarks>
    /// <param name="request">The request, whose URI the client has made absolute by now.</param>
    /// <param name="response">The response.</param>
    /// <param name="body">The response body.</param>
    /// <returns>The exception to throw.</returns>
    private BlueprintApiException CreateErrorResponseException(HttpRequestMessage request, HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        ProblemDetailsDto? problem;

        try
        {
            problem = this.ReadProblemDetails(body);
        }
        catch (JsonException e)
        {
            var notJson = response.StatusCode == HttpStatusCode.NotFound
                ? new BlueprintApiException.ApiProblem(
                    "The remote server responded Not Found",
                    "not_found",
                    $"Response from {DescribeRequestedResource(request)} was 404",
                    status)
                : new BlueprintApiException.ApiProblem(
                    "The remote server did not produce a valid JSON response",
                    "invalid_json",
                    e.Message,
                    status);

            return new BlueprintApiException(notJson, response.StatusCode, body, innerException: null);
        }

        if (problem is null)
        {
            return new BlueprintApiException(
                new BlueprintApiException.ApiProblem(
                    "Response deserialisation failed",
                    "response_empty",
                    "The error response could not be deserialised",
                    (int)HttpStatusCode.BadGateway),
                response.StatusCode,
                body,
                innerException: null);
        }

        var detail = problem.Detail;
        Exception? innerException = null;

        if (status >= 500)
        {
            detail = UpstreamServerErrorDetail;

            if (!string.IsNullOrWhiteSpace(problem.Detail))
            {
                innerException = new InvalidOperationException(problem.Detail);
            }
        }

        // A host exposing exception details writes a 5xx's stack trace as an extension, which a gateway would write back
        // out with every other one; legacy's host wrote it as the detail, replaced above. It is dropped when either the
        // response's status or the problem's says server error: the exception takes the problem's status, so a 4xx whose
        // problem says 500 is re-emitted by a gateway as a 500 with every extension it carries.
        var isServerError = status >= 500 || problem.Status >= 500;
        Dictionary<string, object>? extensions = null;

        if (problem.Extensions is not null)
        {
            // Keyed case-insensitively, each value as legacy's ProblemDetailsJsonConverter read it (Signature365
            // 8b40ecc961, Blueprint.Http/ProblemDetailsJsonConverter.cs:75-91).
            extensions = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            foreach (var (key, value) in problem.Extensions)
            {
                // "instance" in another casing is an extension, as it was to legacy (ReadProblemDetails), and like the member
                // it can name the remote end's internals. A host names an exception's extension keys with its naming
                // policy, so the stack trace is matched whatever word separator that policy writes (stack_trace, stack-trace).
                if (!isServerError
                    || !(IsStackTraceExtension(key)
                         || string.Equals(key, InstanceMemberName, StringComparison.OrdinalIgnoreCase)))
                {
                    extensions[key] = ToLegacyExtensionValue(value)!;
                }
            }
        }

        // Legacy's status was an int its converter left at 0 when the problem had none (legacy ProblemDetails.cs:36-37,
        // ProblemDetailsJsonConverter.cs:63-74), and its client threw with it (legacy BlueprintHttpClient.cs:162, :171).
        return new BlueprintApiException(
            new BlueprintApiException.ApiProblem(problem.Title, problem.Type, detail, problem.Status ?? 0, extensions),
            response.StatusCode,
            body,
            innerException);
    }

    /// <summary>
    /// Reads an error body as legacy's <c>ProblemDetailsJsonConverter</c> read one (Signature365 <c>8b40ecc961</c>,
    /// <c>Blueprint.Http/ProblemDetailsJsonConverter.cs:45-92</c>): <c>type</c>, <c>title</c>, <c>detail</c>,
    /// <c>instance</c> and <c>status</c> by their exact names (<c>reader.ValueTextEquals</c>), and every other member, one of
    /// those five in another casing included, as an extension.
    /// </summary>
    /// <param name="body">The response body.</param>
    /// <returns>The problem, or <see langword="null"/> for a JSON <c>null</c>.</returns>
    /// <exception cref="JsonException">
    /// The body is not JSON, not an object, or has one of the five members as a value of the wrong kind, as legacy's reader
    /// threw for one.
    /// </exception>
    private ProblemDetailsDto? ReadProblemDetails(string body)
    {
        // The client's own reading options apply, except that a document can skip comments but not keep them.
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions
        {
            AllowTrailingCommas = this._jsonOptions.AllowTrailingCommas,
            CommentHandling = this._jsonOptions.ReadCommentHandling == JsonCommentHandling.Disallow ? JsonCommentHandling.Disallow : JsonCommentHandling.Skip,
            MaxDepth = this._jsonOptions.MaxDepth,
        });
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"The error response is a JSON {root.ValueKind}, not an object.");
        }

        var problem = new ProblemDetailsDto();

        foreach (var member in root.EnumerateObject())
        {
            switch (member.Name)
            {
                case "type":
                    problem.Type = ReadProblemString(member);
                    break;
                case "title":
                    problem.Title = ReadProblemString(member);
                    break;
                case "detail":
                    problem.Detail = ReadProblemString(member);
                    break;
                case InstanceMemberName:
                    problem.Instance = ReadProblemString(member);
                    break;
                case "status":
                    problem.Status = member.Value.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.Number when member.Value.TryGetInt32(out var status) => status,
                        _ => throw new JsonException($"The problem's status is not an integer: {member.Value.GetRawText()}"),
                    };
                    break;
                default:
                    (problem.Extensions ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[member.Name] = member.Value.Clone();
                    break;
            }
        }

        return problem;
    }

    /// <summary>
    /// Gets whether <paramref name="key"/> is the stack trace extension in any casing, with or without <c>_</c> or
    /// <c>-</c> between its words.
    /// </summary>
    private static bool IsStackTraceExtension(string key)
    {
        if (string.Equals(key, StackTraceExtensionName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return key.Length == StackTraceExtensionName.Length + 1
            && key[5] is '_' or '-'
            && key.AsSpan(0, 5).Equals("stack", StringComparison.OrdinalIgnoreCase)
            && key.AsSpan(6).Equals("trace", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a 422's body is a problem of its own rather than a validation failure (Symprex/blueprint#235): a JSON object
    /// with no member named exactly <c>errors</c> that names a <c>type</c>, such as an
    /// operation's <c>ApiExceptionFactory</c> with status 422. Such a problem is raised as the <see cref="BlueprintApiException"/>
    /// it is, keeping its type, title, detail and extensions, so that a gateway forward passes it back as it was. Every other
    /// 422 is read as legacy read one (<see cref="ParseValidationException"/>), so a body with <c>errors</c> is a validation
    /// failure whatever its type, as is one that names no type. There is no list of validation types: every validation
    /// problem a host writes has <c>errors</c>, and a body without them that names one keeps it like any other.
    /// </summary>
    /// <param name="body">The 422's body.</param>
    /// <returns><see langword="true"/> when the body is a problem of its own.</returns>
    private bool IsPlainProblem(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, this.CreateDocumentOptions());
            var root = document.RootElement;

            return root.ValueKind == JsonValueKind.Object
                   && !root.TryGetProperty("errors", out _)
                   && root.TryGetProperty("type", out var type)
                   && type.ValueKind == JsonValueKind.String
                   && type.GetString() is { Length: > 0 };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the options a failure's body is parsed with: the client's own reading options, as <see cref="ReadProblemDetails"/>
    /// applies them.
    /// </summary>
    private JsonDocumentOptions CreateDocumentOptions()
    {
        return new JsonDocumentOptions
        {
            AllowTrailingCommas = this._jsonOptions.AllowTrailingCommas,
            CommentHandling = this._jsonOptions.ReadCommentHandling == JsonCommentHandling.Disallow ? JsonCommentHandling.Disallow : JsonCommentHandling.Skip,
            MaxDepth = this._jsonOptions.MaxDepth,
        };
    }

    /// <summary>
    /// Reads a 422 as legacy's client read one, as a <c>ValidationProblemDetails</c> (Signature365 <c>8b40ecc961</c>,
    /// <c>Common.Core/Api/BlueprintHttpClient.cs:125-135</c>): the errors are the member named exactly <c>errors</c>, the
    /// name the host writes (<c>Blueprint.Http/ValidationProblemDetailsJsonConverter.cs:13</c>, <c>:30</c>), read into a
    /// dictionary that is empty without one (<c>:20-21</c>), and the exception is thrown with that dictionary whatever it
    /// holds (<c>:129-131</c>). A JSON <c>null</c> is a <c>response_empty</c> problem (<c>:134</c>).
    /// </summary>
    /// <param name="response">The 422 response.</param>
    /// <param name="body">The response body.</param>
    /// <returns>The exception to throw.</returns>
    private Exception ParseValidationException(HttpResponseMessage response, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, this.CreateDocumentOptions());
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Null)
            {
                return new BlueprintApiException(
                    new BlueprintApiException.ApiProblem(
                        "Response deserialisation failed",
                        "response_empty",
                        "The validation error response could not be deserialised",
                        (int)HttpStatusCode.BadGateway),
                    response.StatusCode,
                    body,
                    innerException: null);
            }

            var errors = root.ValueKind == JsonValueKind.Object
                         && root.TryGetProperty("errors", out var errorsElement)
                         && ReadValidationErrors(errorsElement) is { } readErrors
                ? readErrors
                : [];

            return new ValidationException(errors);
        }
        catch (JsonException)
        {
            return new ValidationException(
                new Dictionary<string, string[]>
                {
                    [string.Empty] = [body],
                });
        }
    }

    /// <summary>
    /// Reads the <c>errors</c> member of a 422 as <c>Deserialize&lt;Dictionary&lt;string, string[]&gt;&gt;</c> read it, by hand:
    /// the transport's own types must not depend on the consumer's resolver, which with reflection disabled supplies no
    /// metadata for them. Keys are kept exactly as sent (a later duplicate replaces an earlier), a value is a JSON array of
    /// strings or <c>null</c>, and a <c>null</c> element is a <see langword="null"/> string, as the serializer read them.
    /// </summary>
    /// <param name="errors">The <c>errors</c> member's value.</param>
    /// <returns>The errors, or <see langword="null"/> for a JSON <c>null</c>.</returns>
    /// <exception cref="JsonException">
    /// The value is not an object, or a member of it is not an array of strings, as the serializer threw for one; the caller
    /// treats it as an unreadable body.
    /// </exception>
    private static Dictionary<string, string[]>? ReadValidationErrors(JsonElement errors)
    {
        if (errors.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (errors.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"The validation errors are a JSON {errors.ValueKind}, not an object.");
        }

        var result = new Dictionary<string, string[]>();

        foreach (var member in errors.EnumerateObject())
        {
            if (member.Value.ValueKind == JsonValueKind.Null)
            {
                result[member.Name] = null!;

                continue;
            }

            if (member.Value.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException($"The validation errors for '{member.Name}' are a JSON {member.Value.ValueKind}, not an array of strings.");
            }

            var messages = new string[member.Value.GetArrayLength()];
            var index = 0;

            foreach (var message in member.Value.EnumerateArray())
            {
                messages[index++] = message.ValueKind switch
                {
                    JsonValueKind.String => message.GetString()!,
                    JsonValueKind.Null => null!,
                    _ => throw new JsonException($"A validation error for '{member.Name}' is a JSON {message.ValueKind}, not a string."),
                };
            }

            result[member.Name] = messages;
        }

        return result;
    }

    /// <summary>
    /// An RFC 9457 / RFC 7807 problem details response as <see cref="ReadProblemDetails"/> reads one, keeping any further
    /// members.
    /// </summary>
    private sealed class ProblemDetailsDto
    {
        public string? Type { get; set; }

        public string? Title { get; set; }

        public string? Detail { get; set; }

        public int? Status { get; set; }

        /// <summary>
        /// Gets or sets the reference to this occurrence, read so that it is not taken for an extension, and never passed
        /// on: legacy's converter read it into a member of its own, which its client never carried.
        /// </summary>
        public string? Instance { get; set; }

        public Dictionary<string, JsonElement>? Extensions { get; set; }
    }
}

