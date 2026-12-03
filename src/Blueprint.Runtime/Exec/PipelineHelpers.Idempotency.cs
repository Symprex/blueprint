using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Blueprint.Http;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Runtime.Http;
using Microsoft.Extensions.Options;

namespace Blueprint.Runtime.Exec;

/// <summary>
/// What the generated pipeline of an operation with a <see cref="IdempotencyKeyAttribute"/> property calls to answer a
/// repeat of a request from its <see cref="IdempotencyRecord"/>, and to record a successful result (ADR 0003).
/// </summary>
public static partial class PipelineHelpers
{
    /// <summary>
    /// The header a replayed answer carries, so a client can tell it from the first.
    /// </summary>
    private const string IdempotentReplayedHeader = "Idempotent-Replayed";

    /// <summary>
    /// The header a request sends its idempotency key in, draft-ietf-httpapi-idempotency-key-header's.
    /// </summary>
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// The longest idempotency key a request may send.
    /// </summary>
    internal const int MaxIdempotencyKeyLength = 255;

    /// <summary>
    /// The problem an operation with an <see cref="IdempotencyKeyAttribute"/> property answers a request with when its key is
    /// missing, empty, only whitespace or over 255 characters: a 400. Its OpenAPI document lists it.
    /// </summary>
    public static readonly ApiExceptionFactory IdempotencyKeyInvalid = new(
        "Invalid idempotency key",
        "idempotency_key_invalid",
        400);

    /// <summary>
    /// The problem an operation with an <see cref="IdempotencyKeyAttribute"/> property answers a request with when its key
    /// was used for a different request: a 422. Its OpenAPI document lists it.
    /// </summary>
    public static readonly ApiExceptionFactory IdempotencyKeyReused = new(
        "Idempotency key reused for a different request",
        "idempotency_key_reused",
        422);

    // What an app with no serializer context of its own writes with, as its HTTP responses are.
    private static readonly JsonSerializerOptions _idempotencyFallbackOptions = new();

    // What a request is hashed with, per operation: the metadata is built once.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ApiOperationDescriptor, JsonTypeInfo> _idempotencyHashTypeInfos = new();

    private static readonly Action<ILogger, string, string, Exception?> _logIdempotentReplay =
        LoggerMessage.Define<string, string>(
            LogLevel.Information,
            new EventId(36, "IdempotentReplay"),
            "{OperationType} was answered from the idempotency record of key {IdempotencyKey} rather than run again");

    /// <summary>
    /// Checks the idempotency key of an operation that only forwards it, a key marked <c>Forwarded</c> or one an
    /// <c>[Expose]</c> gateway carries from its inner operation, before anything is forwarded: such an operation stores
    /// nothing, but refuses what the operation it forwards to would.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    /// <param name="key">The key the caller sent.</param>
    /// <exception cref="ApiException">
    /// The key is only whitespace or over 255 characters, or it is missing or empty where it is forced
    /// (<see cref="ApiOperationDescriptor.IdempotencyKeyForced"/>): a 400.
    /// </exception>
    public static void ValidateForwardedIdempotencyKey(ApiOperationContext context, string? key)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrEmpty(key))
        {
            if (context.Descriptor.IdempotencyKeyForced)
            {
                throw IdempotencyKeyInvalid.Create($"{context.Descriptor.Name} needs an idempotency key, and none was sent.");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw IdempotencyKeyInvalid.Create($"{context.Descriptor.Name} was sent an idempotency key of only whitespace.");
        }

        if (key.Length > MaxIdempotencyKeyLength)
        {
            throw IdempotencyKeyInvalid.Create($"The idempotency key is {key.Length} characters long, and may be at most {MaxIdempotencyKeyLength}.");
        }
    }

    /// <summary>
    /// The idempotency key the request sent, for an operation with no key property of its own (#242): the context's
    /// <see cref="ApiOperationContext.IdempotencyKey"/> when its caller set one, else the first value of the request's
    /// <c>Idempotency-Key</c> header, as it was sent. <see langword="null"/> when there is neither.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    /// <returns>The key, or <see langword="null"/>.</returns>
    public static string? GetRequestIdempotencyKey(ApiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.IdempotencyKey is { } key)
        {
            return key;
        }

        return context.HttpContext?.Request.Headers.TryGetValue(IdempotencyKeyHeader, out var values) == true && values.Count > 0
            ? values[0]
            : null;
    }

    /// <summary>
    /// Whether a root execution of the context's operation answers a repeat by the app-wide key (#242): its app opted in with
    /// <c>UseIdempotencyKeys()</c>, the operation is eligible, and the request sent a key. The generated pipeline then adds
    /// the <c>db-concurrency-conflict</c> rerun a key brings; any other request runs with the operation's own policies.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    /// <returns>Whether it does.</returns>
    public static bool UsesAppWideIdempotencyKey(ApiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return !context.IsNested
            && context.Descriptor.AppWideIdempotencyKey
            && !string.IsNullOrEmpty(UnquoteIdempotencyKey(GetRequestIdempotencyKey(context)));
    }

    /// <summary>
    /// Makes the <see cref="IdempotentRequest"/> of an operation that takes the app-wide key (#242), as
    /// <see cref="CreateIdempotentRequest"/> does a declared key's, from <see cref="GetRequestIdempotencyKey"/> and with the
    /// store-wide retention. <see langword="null"/>, and the pipeline runs as it would without the store, for a nested
    /// execution and for an operation its app did not opt in.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    /// <returns>The request, or <see langword="null"/>.</returns>
    /// <exception cref="ApiException">
    /// The key is only whitespace or over 255 characters, or it is missing or empty where it is forced: a 400.
    /// </exception>
    public static IdempotentRequest? CreateAppWideIdempotentRequest(ApiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.IsNested || !context.Descriptor.AppWideIdempotencyKey
            ? null
            : CreateIdempotentRequest(context, GetRequestIdempotencyKey(context), keyPropertyName: null);
    }

    /// <summary>
    /// Makes the <see cref="IdempotentRequest"/> of the context's operation: the operation's name and the caller scope the
    /// key, and the request is hashed as the app serialises the operation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called once the request is authorised, so the caller is known, and not for a nested execution, whose root owns the
    /// save. The caller is <see cref="ApiOperationContext.UserAuthorisationContext"/>'s <c>Id</c>: with no context, an
    /// anonymous one or no id, the request is refused rather than scoped to a caller others could share, where one would
    /// be answered with another's result. It is refused too when no <see cref="IUnitOfWork"/> is registered, as the
    /// pipeline then makes no save to write the record with.
    /// </para>
    /// <para>
    /// The hash is the lowercase hex SHA-256 of the operation serialised with the app's serializer, leaving out the key
    /// property and every property bound from the caller's auth context, which say who sent the request rather than what
    /// it asked for. So two requests that serialise the same hash the same.
    /// </para>
    /// </remarks>
    /// <param name="context">The operation's context.</param>
    /// <param name="key">The key the caller sent.</param>
    /// <param name="keyPropertyName">
    /// The name of the operation's key property, which is not hashed, or <see langword="null"/> for an app-wide key, which has none.
    /// </param>
    /// <param name="retainForHours">
    /// The key attribute's <c>RetainForHours</c>, or zero to use <see cref="IdempotencyOptions.Retention"/>.
    /// </param>
    /// <returns>
    /// The request, or <see langword="null"/> when no key was sent (null or empty) and neither the operation nor its app
    /// forces one (<see cref="ApiOperationDescriptor.IdempotencyKeyForced"/>): the request then runs as it would without the
    /// store, with nothing looked up or recorded.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The context has no authenticated caller to scope the key to, or no unit of work is registered to write the record, or the
    /// store-wide retention is not positive.
    /// </exception>
    /// <exception cref="ApiException">
    /// The key is only whitespace or over 255 characters, or it is missing or empty where it is forced: a 400.
    /// </exception>
    public static IdempotentRequest? CreateIdempotentRequest(ApiOperationContext context, string? key, string? keyPropertyName, int retainForHours = 0)
    {
        var scope = context.Descriptor.Name;
        key = UnquoteIdempotencyKey(key);

        // The key is optional unless the operation or its app forces it (#213): a request without one runs as it would without
        // the store, so an older client keeps working. An empty key is no key, as a property that defaults to "" cannot tell
        // an absent header from an empty one; a key of only whitespace was sent, and is refused below.
        if (string.IsNullOrEmpty(key) && !context.Descriptor.IdempotencyKeyForced)
        {
            return null;
        }

        // An anonymous context's id may be every anonymous caller's.
        if (context.UserAuthorisationContext is not { IsAnonymous: false, Id: { Length: > 0 } caller })
        {
            throw new InvalidOperationException(
                $"{scope} has an idempotency key, which is scoped to its caller, but it is being executed with no authenticated "
                + "caller to scope it to: its user authorisation context is missing, anonymous or has no id. A key cannot be "
                + "shared between callers, as one would then be answered with another's result.");
        }

        if (context.ServiceProvider.GetService<IUnitOfWork>() is null)
        {
            throw new InvalidOperationException(
                $"{scope} has an idempotency key, but no IUnitOfWork is registered, so the pipeline makes no save to write its "
                + "idempotency record with its change, and every repeat would be run again. Register the unit of work the "
                + "IIdempotencyStore writes through.");
        }

        // The host refuses to start without a store, so this is reached only where that check did not run.
        if (context.ServiceProvider.GetService<IIdempotencyStore>() is null)
        {
            throw new InvalidOperationException(
                $"{scope} has an idempotency key, but no IIdempotencyStore is registered to answer a repeat of a request with. "
                + "Register one with AddMartenIdempotencyStore() or, in tests, AddInMemoryIdempotencyStore().");
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            throw IdempotencyKeyInvalid.Create($"{scope} needs an idempotency key, and none was sent.");
        }

        if (key.Length > MaxIdempotencyKeyLength)
        {
            throw IdempotencyKeyInvalid.Create($"The idempotency key is {key.Length} characters long, and may be at most {MaxIdempotencyKeyLength}.");
        }

        return new IdempotentRequest(scope, caller, key, HashIdempotentRequest(context, keyPropertyName), GetIdempotencyRetention(context, scope, retainForHours));
    }

    /// <summary>
    /// Reads a key sent as draft-ietf-httpapi-idempotency-key-header's Structured Field String (RFC 9651 §3.3.3), quoted
    /// with <c>\"</c> and <c>\\</c> escapes, as its value, so that it is the same key as that value sent bare. A key that
    /// is not one quoted string is returned as it was sent.
    /// </summary>
    /// <param name="key">The key as it was sent.</param>
    /// <returns>The key.</returns>
    internal static string? UnquoteIdempotencyKey(string? key)
    {
        if (key is not { Length: >= 2 } || key[0] != '"' || key[^1] != '"')
        {
            return key;
        }

        var value = new System.Text.StringBuilder(key.Length - 2);
        for (var i = 1; i < key.Length - 1; i++)
        {
            var c = key[i];
            if (c == '\\')
            {
                // Only \" and \\ are escapes; anything else, or a closing quote inside the value, is not one string.
                if (i + 1 >= key.Length - 1 || key[i + 1] is not ('"' or '\\'))
                {
                    return key;
                }

                value.Append(key[++i]);
            }
            else if (c == '"')
            {
                return key;
            }
            else
            {
                value.Append(c);
            }
        }

        return value.ToString();
    }

    /// <summary>
    /// Finds the record of a request already answered and rebuilds its result, or returns <see langword="null"/> when there
    /// is none to answer this request with, and the handler is to run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The result is rebuilt from the record: its status code and the headers it set restored, its content read back as
    /// <typeparamref name="TContent"/>. The record was written before the link step, so the generated pipeline makes the
    /// result's links again for this request, as its link step would have. The response carries
    /// <c>Idempotent-Replayed: true</c>.
    /// </para>
    /// <para>
    /// A content-less record of a 200 is rebuilt as <see cref="NoResultOperationResult"/>, which a host writes as a
    /// <c>StatusCodeResult.OK</c> is; other content-less statuses as the <see cref="StatusCodeResult"/> of that status.
    /// </para>
    /// </remarks>
    /// <typeparam name="TContent">
    /// The content of the operation's declared result, or <see cref="object"/> when it has none or more than one.
    /// </typeparam>
    /// <param name="context">The operation's context.</param>
    /// <param name="request">The request, from <see cref="CreateIdempotentRequest"/>.</param>
    /// <param name="logger">The pipeline's logger, which a replay is logged to.</param>
    /// <returns>The replayed result, or <see langword="null"/>.</returns>
    /// <exception cref="ApiException">The live record is of a different request: a 422.</exception>
    public static async ValueTask<OperationResult?> FindIdempotentReplayAsync<TContent>(ApiOperationContext context, IdempotentRequest request, ILogger logger)
        where TContent : notnull
    {
        var store = context.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        var record = await store.FindAsync(request.Scope, request.Caller, request.Key, context.OperationCancelled).ConfigureAwait(false);

        // An expired record is absent, as the store's own save treats it: the request runs, and its record replaces it.
        if (record is null || record.ExpiresAt <= (context.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow())
        {
            return null;
        }

        // A different request sent with the same key is not answered with this one's result, nor run.
        if (!string.Equals(record.RequestHash, request.RequestHash, StringComparison.Ordinal))
        {
            throw IdempotencyKeyReused.Create(
                $"The idempotency key '{request.Key}' was used for a different request, so this one is not answered with that one's result.");
        }

        var result = record.ResourceEvent is { } recordedEvent
            ? await RebuildIdempotentResourceEventAsync<TContent>(context, record, recordedEvent, logger).ConfigureAwait(false)
            : RebuildIdempotentResult<TContent>(context, record);

        if (context.HttpContext is { } httpContext)
        {
            httpContext.Response.Headers[IdempotentReplayedHeader] = "true";
        }

        _logIdempotentReplay(logger, context.Descriptor.Name, request.Key, null);
        context.Activity?.AddEvent(new ActivityEvent("blueprint.operation.idempotent_replay"));

        return result;
    }

    /// <summary>
    /// Adds the record of <paramref name="result"/> to the <see cref="IIdempotencyStore"/>, to be written by the unit of
    /// work save that follows, with the change, or not at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called before the save, only for a successful result. Of those it records an <see cref="OkResult"/> (and the headers
    /// it set), a <see cref="CreatedResult"/>, an <see cref="AcceptedResult"/>, a <see cref="StatusCodeResult"/> and a
    /// <see cref="NoResultOperationResult"/>; any other answer (a 404, a 409, a redirect, a <see cref="StatusCodeResult"/> of 400 or above) is not recorded, and a repeat of
    /// it runs again. The content is written with the app's serializer before the link step, so it holds no links.
    /// </para>
    /// <para>
    /// A resource event is recorded too (#213), as an <see cref="IdempotencyResourceEvent"/>: its event id, change type,
    /// resource id, the metadata and changed values its handler gave it and its data or, for a self-queried event, its self
    /// query, but never its <c>SecureData</c>. A self-queried event's pipeline adds the record as the handler returns, before
    /// the self query's save, which so writes it with the change.
    /// </para>
    /// </remarks>
    /// <param name="context">The operation's context.</param>
    /// <param name="request">The request, from <see cref="CreateIdempotentRequest"/>.</param>
    /// <param name="result">The handler's successful result.</param>
    public static void AddIdempotencyRecord(ApiOperationContext context, IdempotentRequest request, OperationResult result)
    {
        int statusCode;
        object? content = null;
        Dictionary<string, string[]>? headers = null;
        IdempotencyResourceEvent? resourceEvent = null;

        switch (result)
        {
            // A conditional read's answer, never a change's.
            case INotModifiedResult:
                return;

            case OkResult ok:
                statusCode = 200;
                content = ok.Content;

                if (ok.HasHeaders)
                {
                    headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

                    foreach (var (name, values) in ok.Headers)
                    {
                        headers[name] = values.ToArray()!;
                    }
                }

                break;

            case CreatedResult created:
                statusCode = 201;
                content = created.Content;
                break;

            case AcceptedResult accepted:
                statusCode = 202;
                content = accepted.Content;
                break;

            case StatusCodeResult status:
                statusCode = status.StatusCode;

                if (statusCode >= 400)
                {
                    return;
                }

                break;

            case NoResultOperationResult:
                statusCode = 200;
                break;

            case ResourceEventResult eventResult:
                statusCode = MapIdempotentChangeTypeToStatusCode(eventResult.ChangeType);
                content = eventResult.Content;
                resourceEvent = CreateIdempotencyResourceEvent(
                    context,
                    IdempotencyResourceEventKind.ResourceEventResult,
                    eventResult.EventId,
                    eventResult.ChangeType,
                    eventResult.ResourceId,
                    selfQuery: null,
                    eventResult.Metadata,
                    eventResult.ChangedValues,
                    eventResult.CorrelationId);
                break;

            case KeyOnlyResourceEventResult keyOnly:
                statusCode = MapIdempotentChangeTypeToStatusCode(keyOnly.ChangeType);
                resourceEvent = CreateIdempotencyResourceEvent(
                    context,
                    IdempotencyResourceEventKind.KeyOnlyResourceEventResult,
                    keyOnly.EventId,
                    keyOnly.ChangeType,
                    keyOnly.ResourceId,
                    selfQuery: null,
                    metadata: null,
                    changedValues: null,
                    correlationId: null);
                break;

            // Recorded as the handler returns, before its self query has loaded the content: a replay runs it again.
            case IDeferredResourceEventResult deferred:
                statusCode = MapIdempotentChangeTypeToStatusCode(deferred.ChangeType);
                content = deferred.ResolvedContent;
                resourceEvent = CreateIdempotencyResourceEvent(
                    context,
                    IdempotencyResourceEventKind.DeferredResourceEventResult,
                    deferred.EventId,
                    deferred.ChangeType,
                    deferred.ResourceId,
                    content is null ? deferred.SelfQuery : null,
                    deferred.Metadata,
                    changedValues: null,
                    deferred.CorrelationId);
                break;

            // Legacy answered every resource event as a 200 with the event (HttpOperationResultExecutor).
            case ResourceEvent legacy:
                statusCode = 200;
                content = legacy.Data;
                resourceEvent = CreateIdempotencyResourceEvent(
                    context,
                    IdempotencyResourceEventKind.ResourceEvent,
                    legacy.EventId,
                    (ChangeType)legacy.ChangeType,
                    legacy.Data is IHaveResourceKey { ResourceKey: { } resourceKey } ? resourceKey : null,
                    content is null ? legacy.SelfQuery : null,
                    legacy.Metadata.Count > 0 ? legacy.Metadata : null,
                    legacy.ChangedValues,
                    legacy.CorrelationId);
                break;

            default:
                return;
        }

        var now = (context.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        context.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId(request.Scope, request.Caller, request.Key),
            RequestHash = request.RequestHash,
            StatusCode = statusCode,
            Headers = headers ?? new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase),
            Content = content is null ? null : JsonSerializer.Serialize(content, GetIdempotencyTypeInfo(context, content.GetType())),
            ResourceEvent = resourceEvent,
            CreatedAt = now,
            ExpiresAt = now + request.Retention,
        });
    }

    /// <summary>
    /// Makes the record of a resource event: never its <c>SecureData</c>, which no parameter takes.
    /// </summary>
    private static IdempotencyResourceEvent CreateIdempotencyResourceEvent(
        ApiOperationContext context,
        IdempotencyResourceEventKind kind,
        string eventId,
        ChangeType changeType,
        string? resourceId,
        object? selfQuery,
        Dictionary<string, object>? metadata,
        Dictionary<string, object>? changedValues,
        string? correlationId)
    {
        return new IdempotencyResourceEvent
        {
            Kind = kind,
            EventId = eventId,
            ChangeType = changeType,
            ResourceId = string.IsNullOrEmpty(resourceId) ? null : resourceId,
            SelfQueryOperation = selfQuery?.GetType().FullName,
            SelfQuery = selfQuery is null ? null : JsonSerializer.Serialize(selfQuery, GetIdempotencyTypeInfo(context, selfQuery.GetType())),
            Metadata = metadata is null ? null : JsonSerializer.Serialize(metadata, GetIdempotencyTypeInfo(context, typeof(Dictionary<string, object>))),
            ChangedValues = changedValues is null ? null : JsonSerializer.Serialize(changedValues, GetIdempotencyTypeInfo(context, typeof(Dictionary<string, object>))),
            CorrelationId = correlationId,
        };
    }

    /// <summary>
    /// The status a resource event result is answered with, as <c>HttpOperationResultExecutor</c> maps its change type.
    /// </summary>
    private static int MapIdempotentChangeTypeToStatusCode(ChangeType changeType)
    {
        return changeType switch
        {
            ChangeType.Created => 201,
            ChangeType.Deleted => 204,
            _ => 200,
        };
    }

    /// <summary>
    /// Rebuilds the resource event a record holds, running its self query again for its data when it had one (#213).
    /// </summary>
    /// <remarks>
    /// A self-queried event's data is not stored: the record is added before the self query's save, so it commits with the
    /// change, and the data did not exist yet. The self query runs as the first answer's did, through the app's executor with
    /// authorisation skipped, but with nothing to save first, and best effort: a failure leaves the event without data. A
    /// legacy event is stamped and given its href again, for this request, as its first answer was; nothing is audited.
    /// </remarks>
    private static async ValueTask<OperationResult> RebuildIdempotentResourceEventAsync<TContent>(
        ApiOperationContext context,
        IdempotencyRecord record,
        IdempotencyResourceEvent recorded,
        ILogger logger)
        where TContent : notnull
    {
        var content = record.Content is null ? (object?)null : JsonSerializer.Deserialize(record.Content, GetIdempotencyTypeInfo(context, typeof(TContent)));
        var metadata = ReadIdempotentValues(context, recorded.Metadata);
        var changedValues = ReadIdempotentValues(context, recorded.ChangedValues);
        var selfQuery = ReadIdempotentSelfQuery(context, recorded);
        var executor = context.ServiceProvider.GetService<BlueprintAppExecutor>();
        var operationTypeName = context.Descriptor.OperationType.Name;

        switch (recorded.Kind)
        {
            case IdempotencyResourceEventKind.ResourceEventResult:
                {
                    var typed = (TContent)(content ?? throw MissingIdempotentContent(record));
                    var result = string.IsNullOrEmpty(recorded.ResourceId)
                        ? new ResourceEventResult<TContent>(recorded.ChangeType, recorded.EventId, typed)
                        : new ResourceEventResult<TContent>(recorded.ChangeType, recorded.EventId, recorded.ResourceId, typed);

                    foreach (var (key, value) in metadata ?? [])
                    {
                        result.WithMetadata(key, value);
                    }

                    foreach (var (key, value) in changedValues ?? [])
                    {
                        result.WithChangedValue(key, value);
                    }

                    result.CorrelationId = recorded.CorrelationId;
                    return result;
                }

            case IdempotencyResourceEventKind.KeyOnlyResourceEventResult:
                return string.IsNullOrEmpty(recorded.ResourceId) || string.IsNullOrEmpty(recorded.EventId)
                    ? new KeyOnlyResourceEventResult(recorded.ChangeType)
                    : new KeyOnlyResourceEventResult(recorded.ChangeType, recorded.EventId, recorded.ResourceId);

            case IdempotencyResourceEventKind.DeferredResourceEventResult:
                {
                    var query = selfQuery ?? content ?? throw MissingIdempotentContent(record);
                    var deferred = string.IsNullOrEmpty(recorded.ResourceId)
                        ? new DeferredResourceEventResult<TContent>(recorded.ChangeType, recorded.EventId, query)
                        : new DeferredResourceEventResult<TContent>(recorded.ChangeType, recorded.EventId, recorded.ResourceId, query);

                    foreach (var (key, value) in metadata ?? [])
                    {
                        deferred.WithMetadata(key, value);
                    }

                    deferred.CorrelationId = recorded.CorrelationId;

                    if (content is not null)
                    {
                        deferred.SetResolvedContent(content);
                    }
                    else if (executor is not null)
                    {
                        await ResolveDeferredResourceEventCoreAsync(executor, context, deferred, logger, operationTypeName, ConcurrencyConflictErrors.Default, saveFirst: false).ConfigureAwait(false);
                    }

                    return deferred;
                }

            case IdempotencyResourceEventKind.ResourceEvent:
                {
                    var changeType = (ResourceEventChangeType)recorded.ChangeType;
                    var legacy = content is not null
                        ? new ResourceEvent(changeType, recorded.EventId, content)
                        : new ResourceEvent(changeType, recorded.EventId, typeof(TContent), selfQuery as IQuery ?? throw MissingIdempotentContent(record));

                    legacy.ResourceType = typeof(TContent);
                    legacy.Created = record.CreatedAt;
                    legacy.ChangedValues = changedValues;
                    legacy.CorrelationId = recorded.CorrelationId;

                    foreach (var (key, value) in metadata ?? [])
                    {
                        legacy.Metadata[key] = value;
                    }

                    // A deleted resource cannot be loaded, so its first answer did not try (ResolveResourceEventSelfQueryAsync).
                    if (legacy is { SelfQuery: not null, Data: null } && changeType != ResourceEventChangeType.Deleted && executor is not null)
                    {
                        await ResolveResourceEventSelfQueryCoreAsync(executor, context, legacy, logger, operationTypeName, ConcurrencyConflictErrors.Default, saveFirst: false).ConfigureAwait(false);
                    }

                    StampResourceEvent(context, legacy);
                    legacy.CorrelationId ??= context.Activity?.Id;
                    PopulateResourceEventHref(context, legacy);
                    return legacy;
                }

            default:
                throw new InvalidOperationException($"The idempotency record '{record.Id}' holds a resource event of kind {recorded.Kind}, which this version cannot replay.");
        }
    }

    private static InvalidOperationException MissingIdempotentContent(IdempotencyRecord record)
    {
        return new InvalidOperationException($"The idempotency record '{record.Id}' holds a resource event with neither its data nor a self query to load it with.");
    }

    private static Dictionary<string, object>? ReadIdempotentValues(ApiOperationContext context, string? json)
    {
        return json is null
            ? null
            : (Dictionary<string, object>?)JsonSerializer.Deserialize(json, GetIdempotencyTypeInfo(context, typeof(Dictionary<string, object>)));
    }

    /// <summary>
    /// Reads a recorded self query back as the app's operation of the type it names, or <see langword="null"/> when it has none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The app has no operation of the recorded type.</exception>
    private static object? ReadIdempotentSelfQuery(ApiOperationContext context, IdempotencyResourceEvent recorded)
    {
        if (recorded.SelfQuery is null || recorded.SelfQueryOperation is null)
        {
            return null;
        }

        // Found among the app's own operations, never by loading a type the stored name gives.
        var descriptor = context.App.Operations.FirstOrDefault(d => string.Equals(d.OperationType.FullName, recorded.SelfQueryOperation, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"The self query of a recorded resource event is a {recorded.SelfQueryOperation}, which is not an operation of this app, so the event cannot be replayed.");

        return JsonSerializer.Deserialize(recorded.SelfQuery, GetIdempotencyTypeInfo(context, descriptor.OperationType));
    }

    private static TimeSpan GetIdempotencyRetention(ApiOperationContext context, string scope, int retainForHours)
    {
        if (retainForHours > 0)
        {
            return TimeSpan.FromHours(retainForHours);
        }

        var retention = context.ServiceProvider.GetService<IOptions<IdempotencyOptions>>()?.Value.Retention ?? new IdempotencyOptions().Retention;

        if (retention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"IdempotencyOptions.Retention is {retention}, so the idempotency record of {scope} would expire as soon as it is made. Set it to a positive time, or set RetainForHours on the operation's [IdempotencyKey].");
        }

        return retention;
    }

    private static OperationResult RebuildIdempotentResult<TContent>(ApiOperationContext context, IdempotencyRecord record)
        where TContent : notnull
    {
        if (record.Content is null)
        {
            return record.StatusCode switch
            {
                200 => NoResultOperationResult.Instance,
                201 => StatusCodeResult.Created.Instance,
                202 => StatusCodeResult.Accepted.Instance,
                204 => StatusCodeResult.NoContent.Instance,
                var other => new ReplayedStatusCodeResult(other),
            };
        }

        var content = (TContent)JsonSerializer.Deserialize(record.Content, GetIdempotencyTypeInfo(context, typeof(TContent)))!;

        switch (record.StatusCode)
        {
            case 200:
                var ok = new OkResult<TContent>(content);

                foreach (var (name, values) in record.Headers)
                {
                    ok.Headers[name] = new Microsoft.Extensions.Primitives.StringValues(values);
                }

                return ok;

            case 201:
                return new CreatedResult<TContent>(content);

            case 202:
                return new AcceptedResult<TContent>(content);

            default:
                throw new InvalidOperationException(
                    $"The idempotency record '{record.Id}' holds content answered with a {record.StatusCode}, which is not a status "
                    + "a generated pipeline records content for.");
        }
    }

    private static string HashIdempotentRequest(ApiOperationContext context, string? keyPropertyName)
    {
        var operation = context.Operation;
        var typeInfo = _idempotencyHashTypeInfos.GetValue(
            context.Descriptor,
            _ => CreateHashTypeInfo(context, operation.GetType(), keyPropertyName));

        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(operation, typeInfo)));
    }

    /// <summary>
    /// The metadata the request is hashed with: the app's own for the operation, without the properties
    /// <see cref="GetUnhashedJsonNames"/> names, which are left out of the serialisation rather than filtered from it, as a
    /// property the runtime fills (a <see cref="CancellationToken"/>) is one the serializer cannot write.
    /// </summary>
    private static JsonTypeInfo CreateHashTypeInfo(ApiOperationContext context, Type operationType, string? keyPropertyName)
    {
        var appInfo = GetIdempotencyTypeInfo(context, operationType);
        var unhashed = GetUnhashedJsonNames(context.Descriptor, appInfo, keyPropertyName);
        var resolver = appInfo.Options.TypeInfoResolver
            ?? throw new InvalidOperationException($"The serializer options of {context.Descriptor.Name} have no type info resolver to hash its request with.");

        var options = new JsonSerializerOptions(appInfo.Options)
        {
            TypeInfoResolver = resolver.WithAddedModifier(info =>
                {
                    if (info.Type != operationType)
                    {
                        return;
                    }

                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        // The property ownership records no entry for a property the runtime fills, so those are known by type.
                        if (unhashed.Contains(info.Properties[i].Name) || info.Properties[i].PropertyType == typeof(CancellationToken) || info.Properties[i].PropertyType == typeof(ILogger))
                        {
                            info.Properties.RemoveAt(i);
                        }
                    }
                }),
        };

        return options.GetTypeInfo(operationType);
    }

    /// <summary>
    /// The JSON names of the operation's key property and of the properties its binding fills from the caller's auth
    /// context or the runtime (as <see cref="OperationPropertyOwnershipFeatureData"/> records them, a route value winning over the auth
    /// context), none of which is hashed.
    /// </summary>
    private static HashSet<string> GetUnhashedJsonNames(ApiOperationDescriptor descriptor, JsonTypeInfo typeInfo, string? keyPropertyName)
    {
        var unhashed = new HashSet<string>(StringComparer.Ordinal);

        if (keyPropertyName is not null)
        {
            unhashed.Add(keyPropertyName);
        }

        if (descriptor.TryGetFeatureData<OperationPropertyOwnershipFeatureData>(out var ownership))
        {
            foreach (var entry in ownership.Entries)
            {
                if (entry.Source is PropertyBindingSource.AuthContext or PropertyBindingSource.System)
                {
                    unhashed.Add(entry.PropertyName);
                }
            }
        }

        var jsonNames = new HashSet<string>(StringComparer.Ordinal);
        var namingPolicy = typeInfo.Options.PropertyNamingPolicy;

        foreach (var property in typeInfo.Properties)
        {
            var isUnhashed = property.AttributeProvider is MemberInfo member
                ? unhashed.Contains(member.Name)
                : unhashed.Any(name => string.Equals(namingPolicy?.ConvertName(name) ?? name, property.Name, StringComparison.Ordinal));

            if (isUnhashed)
            {
                jsonNames.Add(property.Name);
            }
        }

        return jsonNames;
    }

    /// <summary>
    /// The metadata a record's content and a request's hash are written with: the app's serializer context's, as its HTTP
    /// responses are, falling back as they do for a type the context does not register.
    /// </summary>
    private static JsonTypeInfo GetIdempotencyTypeInfo(ApiOperationContext context, Type type)
    {
        var app = context.App;

        return SerializerContextTypeInfoCache.Get(app, type, context.ServiceProvider)
            ?? (SerializerContextTypeInfoCache.GetUncoveredRootOptions(app, context.ServiceProvider)
                ?? SerializerContextTypeInfoCache.GetFallbackOptions(app.AppOwnedSerializerContext?.Options ?? _idempotencyFallbackOptions))
                .GetTypeInfo(type);
    }

    /// <summary>
    /// A replayed <see cref="StatusCodeResult"/> of a status none of its own singletons has.
    /// </summary>
    private sealed class ReplayedStatusCodeResult(int statusCode) : StatusCodeResult(statusCode);
}
