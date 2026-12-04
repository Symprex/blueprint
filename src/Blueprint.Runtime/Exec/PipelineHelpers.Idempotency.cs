using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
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
    /// The longest idempotency key a request may send.
    /// </summary>
    internal const int MaxIdempotencyKeyLength = IdempotencyKey.MaxLength;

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

        // A string key keeps the rules it had before IdempotencyKey (#250): any characters, so only that fault is passed.
        switch (IdempotencyKey.Check(key))
        {
            case IdempotencyKeyFault.Missing when context.Descriptor.IdempotencyKeyForced:
                throw IdempotencyKeyInvalid.Create($"{context.Descriptor.Name} needs an idempotency key, and none was sent.");

            case IdempotencyKeyFault.Whitespace:
                throw IdempotencyKeyInvalid.Create($"{context.Descriptor.Name} was sent an idempotency key of only whitespace.");

            case IdempotencyKeyFault.TooLong:
                throw IdempotencyKeyInvalid.Create(IdempotencyKey.Describe(IdempotencyKeyFault.TooLong, key));
        }
    }

    /// <summary>
    /// Checks the <see cref="IdempotencyKey"/> of an operation that only forwards it, as
    /// <see cref="ValidateForwardedIdempotencyKey(ApiOperationContext, string?)"/> checks a <see cref="string"/> one: a key
    /// that exists is valid, so only a missing one, where it is forced, is refused.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    /// <param name="key">The key the caller sent, or <see langword="null"/> for none.</param>
    /// <exception cref="ApiException">The key is missing where it is forced: a 400.</exception>
    public static void ValidateForwardedIdempotencyKey(ApiOperationContext context, IdempotencyKey? key)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (key is null && context.Descriptor.IdempotencyKeyForced)
        {
            throw IdempotencyKeyInvalid.Create($"{context.Descriptor.Name} needs an idempotency key, and none was sent.");
        }
    }

    /// <summary>
    /// Reads an <see cref="IdempotencyKey"/> property's <c>Idempotency-Key</c> header, which the generated binding calls
    /// in place of the parse a value type's header otherwise gets (#250): a header that is not a key is the idempotency
    /// 400 a <see cref="string"/> key gets, not a binding failure.
    /// </summary>
    /// <param name="value">The header's first value.</param>
    /// <returns>The key, or <see langword="null"/> for an empty header, which is no key, as it is for a string key.</returns>
    /// <exception cref="ApiException">The header is not a key: a 400 (<c>idempotency_key_invalid</c>) saying why.</exception>
    public static IdempotencyKey? BindIdempotencyKeyHeader(string? value)
    {
        return IdempotencyKey.Parse(value, out var key, out var unquoted) switch
        {
            null => key,
            IdempotencyKeyFault.Missing => null,
            var fault => throw IdempotencyKeyInvalid.Create(IdempotencyKey.Describe(fault.Value, unquoted)),
        };
    }

    /// <summary>
    /// Makes the <see cref="IdempotentRequest"/> of the context's operation: the operation's full type name and the caller
    /// scope the key, and the request is hashed as the app serialises the operation.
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
    /// <param name="keyPropertyName">The name of the operation's key property, which is not hashed.</param>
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
    public static IdempotentRequest? CreateIdempotentRequest(ApiOperationContext context, string? key, string keyPropertyName, int retainForHours = 0)
    {
        key = UnquoteIdempotencyKey(key);

        // A string key keeps the rules it had before IdempotencyKey (#250): any characters.
        var fault = IdempotencyKey.Check(key);

        return CreateIdempotentRequest(context, key, fault == IdempotencyKeyFault.DisallowedCharacter ? null : fault, keyPropertyName, retainForHours);
    }

    /// <summary>
    /// Makes the <see cref="IdempotentRequest"/> of the context's operation from its <see cref="IdempotencyKey"/> (#250), as
    /// <see cref="CreateIdempotentRequest(ApiOperationContext, string?, string, int)"/> does from a <see cref="string"/>
    /// one: a key that exists passed its check when it was made, so only a missing one is left to answer.
    /// </summary>
    /// <param name="context">The operation's context.</param>
    /// <param name="key">The key the caller sent, or <see langword="null"/> for none.</param>
    /// <param name="keyPropertyName">The name of the operation's key property, which is not hashed.</param>
    /// <param name="retainForHours">
    /// The key attribute's <c>RetainForHours</c>, or zero to use <see cref="IdempotencyOptions.Retention"/>.
    /// </param>
    /// <returns>The request, or <see langword="null"/> when no key was sent and none is forced.</returns>
    /// <exception cref="InvalidOperationException">
    /// The context has no authenticated caller to scope the key to, or no unit of work is registered to write the record, or the
    /// store-wide retention is not positive.
    /// </exception>
    /// <exception cref="ApiException">The key is missing where it is forced: a 400.</exception>
    public static IdempotentRequest? CreateIdempotentRequest(ApiOperationContext context, IdempotencyKey? key, string keyPropertyName, int retainForHours = 0)
    {
        return key is { } sent
            ? CreateIdempotentRequest(context, sent.Value, null, keyPropertyName, retainForHours)
            : CreateIdempotentRequest(context, null, IdempotencyKeyFault.Missing, keyPropertyName, retainForHours);
    }

    /// <summary>
    /// Makes the <see cref="IdempotentRequest"/> of a key already unquoted and checked, with what its check found wrong.
    /// </summary>
    private static IdempotentRequest? CreateIdempotentRequest(ApiOperationContext context, string? key, IdempotencyKeyFault? fault, string keyPropertyName, int retainForHours)
    {
        var name = context.Descriptor.Name;

        // The key is optional unless the operation or its app forces it (#213): a request without one runs as it would without
        // the store, so an older client keeps working. An empty key is no key, as a property that defaults to "" cannot tell
        // an absent header from an empty one; a key of only whitespace was sent, and is refused below.
        if (fault == IdempotencyKeyFault.Missing && !context.Descriptor.IdempotencyKeyForced)
        {
            return null;
        }

        // An anonymous context's id may be every anonymous caller's.
        if (context.UserAuthorisationContext is not { IsAnonymous: false, Id: { Length: > 0 } caller })
        {
            throw new InvalidOperationException(
                $"{name} has an idempotency key, which is scoped to its caller, but it is being executed with no authenticated "
                + "caller to scope it to: its user authorisation context is missing, anonymous or has no id. A key cannot be "
                + "shared between callers, as one would then be answered with another's result.");
        }

        if (context.ServiceProvider.GetService<IUnitOfWork>() is null)
        {
            throw new InvalidOperationException(
                $"{name} has an idempotency key, but no IUnitOfWork is registered, so the pipeline makes no save to write its "
                + "idempotency record with its change, and every repeat would be run again. Register the unit of work the "
                + "IIdempotencyStore writes through.");
        }

        // The host refuses to start without a store, so this is reached only where that check did not run.
        if (context.ServiceProvider.GetService<IIdempotencyStore>() is null)
        {
            throw new InvalidOperationException(
                $"{name} has an idempotency key, but no IIdempotencyStore is registered to answer a repeat of a request with. "
                + "Register one with AddMartenIdempotencyStore() or, in tests, AddInMemoryIdempotencyStore().");
        }

        switch (fault)
        {
            case IdempotencyKeyFault.Missing or IdempotencyKeyFault.Whitespace:
                throw IdempotencyKeyInvalid.Create($"{name} needs an idempotency key, and none was sent.");

            case { } other:
                throw IdempotencyKeyInvalid.Create(IdempotencyKey.Describe(other, key));
        }

        return new IdempotentRequest(GetIdempotencyScope(context.Descriptor), caller, key!, HashIdempotentRequest(context, keyPropertyName), GetIdempotencyRetention(context, name, retainForHours));
    }

    /// <summary>
    /// The scope of an operation's keys: its type's full name. Its descriptor name is unique only within one app (BP009), and
    /// two apps can share a store, as a gateway can with the operation it exposes under that operation's name.
    /// </summary>
    /// <param name="descriptor">The operation's descriptor.</param>
    /// <returns>The scope.</returns>
    private static string GetIdempotencyScope(ApiOperationDescriptor descriptor)
    {
        return descriptor.OperationType.FullName ?? descriptor.Name;
    }

    /// <summary>
    /// Reads a key sent as draft-ietf-httpapi-idempotency-key-header's Structured Field String (RFC 9651 §3.3.3), quoted
    /// with <c>\"</c> and <c>\\</c> escapes, as its value, so that it is the same key as that value sent bare. A key that
    /// is not one quoted string is returned as it was sent. <see cref="IdempotencyKey"/> reads its own the same way.
    /// </summary>
    /// <param name="key">The key as it was sent.</param>
    /// <returns>The key.</returns>
    internal static string? UnquoteIdempotencyKey(string? key)
    {
        return IdempotencyKey.Unquote(key);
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
    /// <param name="request">The request, from <c>CreateIdempotentRequest</c>.</param>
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
            ? RebuildIdempotentResourceEvent<TContent>(context, record, recordedEvent)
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
    /// A resource event the handler gave its data, a <see cref="ResourceEventResult"/> or a
    /// <see cref="KeyOnlyResourceEventResult"/>, is recorded too (#213), as an <see cref="IdempotencyResourceEvent"/>: its
    /// event id, change type, resource id, the metadata and changed values its handler gave it and its data, but never its
    /// <c>SecureData</c>. A self-queried event is refused at compile time (BPP012): its data is loaded after the save.
    /// </para>
    /// </remarks>
    /// <param name="context">The operation's context.</param>
    /// <param name="request">The request, from <c>CreateIdempotentRequest</c>.</param>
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
                    metadata: null,
                    changedValues: null,
                    correlationId: null);
                break;

            // A self-queried event (a DeferredResourceEventResult<T>, a legacy ResourceEvent) is refused by BPP012, and is
            // never recorded: its data is loaded after the save, so a replay could only load it again.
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
    /// Rebuilds the resource event a record holds, from what was stored: its data as the first answer returned it, never
    /// loaded again (#213).
    /// </summary>
    private static OperationResult RebuildIdempotentResourceEvent<TContent>(
        ApiOperationContext context,
        IdempotencyRecord record,
        IdempotencyResourceEvent recorded)
        where TContent : notnull
    {
        switch (recorded.Kind)
        {
            case IdempotencyResourceEventKind.ResourceEventResult:
                {
                    var content = record.Content is null
                        ? throw MissingIdempotentContent(record)
                        : (TContent)JsonSerializer.Deserialize(record.Content, GetIdempotencyTypeInfo(context, typeof(TContent)))!;
                    var result = string.IsNullOrEmpty(recorded.ResourceId)
                        ? new ResourceEventResult<TContent>(recorded.ChangeType, recorded.EventId, content)
                        : new ResourceEventResult<TContent>(recorded.ChangeType, recorded.EventId, recorded.ResourceId, content);

                    foreach (var (key, value) in ReadIdempotentValues(context, recorded.Metadata) ?? [])
                    {
                        result.WithMetadata(key, value);
                    }

                    foreach (var (key, value) in ReadIdempotentValues(context, recorded.ChangedValues) ?? [])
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

            default:
                throw new InvalidOperationException($"The idempotency record '{record.Id}' holds a resource event of kind {recorded.Kind}, which this version cannot replay.");
        }
    }

    private static InvalidOperationException MissingIdempotentContent(IdempotencyRecord record)
    {
        return new InvalidOperationException($"The idempotency record '{record.Id}' holds a resource event without its data.");
    }

    private static Dictionary<string, object>? ReadIdempotentValues(ApiOperationContext context, string? json)
    {
        return json is null
            ? null
            : (Dictionary<string, object>?)JsonSerializer.Deserialize(json, GetIdempotencyTypeInfo(context, typeof(Dictionary<string, object>)));
    }

    private static TimeSpan GetIdempotencyRetention(ApiOperationContext context, string name, int retainForHours)
    {
        if (retainForHours > 0)
        {
            return TimeSpan.FromHours(retainForHours);
        }

        var retention = context.ServiceProvider.GetService<IOptions<IdempotencyOptions>>()?.Value.Retention ?? new IdempotencyOptions().Retention;

        if (retention <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"IdempotencyOptions.Retention is {retention}, so the idempotency record of {name} would expire as soon as it is made. Set it to a positive time, or set RetainForHours on the operation's [IdempotencyKey].");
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

    private static string HashIdempotentRequest(ApiOperationContext context, string keyPropertyName)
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
    private static JsonTypeInfo CreateHashTypeInfo(ApiOperationContext context, Type operationType, string keyPropertyName)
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
    private static HashSet<string> GetUnhashedJsonNames(ApiOperationDescriptor descriptor, JsonTypeInfo typeInfo, string keyPropertyName)
    {
        var unhashed = new HashSet<string>(StringComparer.Ordinal) { keyPropertyName };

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
