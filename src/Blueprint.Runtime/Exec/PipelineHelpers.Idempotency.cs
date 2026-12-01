using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Runtime.Http;

namespace Blueprint.Runtime.Exec;

/// <summary>
/// What the generated pipeline of an operation with a <see cref="IdempotencyKeyAttribute"/> property calls to answer a
/// repeat of a request from its <see cref="IdempotencyRecord"/>, and to record a successful result (ADR 0002).
/// </summary>
public static partial class PipelineHelpers
{
    /// <summary>
    /// The header a replayed answer carries, so a client can tell it from the first.
    /// </summary>
    private const string IdempotentReplayedHeader = "Idempotent-Replayed";

    /// <summary>
    /// How long a record answers a repeat of its key: a day (ADR 0002).
    /// </summary>
    private static readonly TimeSpan _idempotencyRetention = TimeSpan.FromHours(24);

    // What an app with no serializer context of its own writes with, as its HTTP responses are.
    private static readonly JsonSerializerOptions _idempotencyFallbackOptions = new();

    private static readonly Action<ILogger, string, string, Exception?> _logIdempotentReplay =
        LoggerMessage.Define<string, string>(
            LogLevel.Information,
            new EventId(36, "IdempotentReplay"),
            "{OperationType} was answered from the idempotency record of key {IdempotencyKey} rather than run again");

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
    /// <param name="keyPropertyName">The name of the operation's key property, which is not hashed.</param>
    /// <returns>The request.</returns>
    /// <exception cref="InvalidOperationException">
    /// The context has no authenticated caller to scope the key to, or no unit of work is registered to write the record.
    /// </exception>
    public static IdempotentRequest CreateIdempotentRequest(ApiOperationContext context, string? key, string keyPropertyName)
    {
        var scope = context.Descriptor.Name;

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

        return new IdempotentRequest(scope, caller, key ?? string.Empty, HashIdempotentRequest(context, keyPropertyName));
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
    public static async ValueTask<OperationResult?> FindIdempotentReplayAsync<TContent>(ApiOperationContext context, IdempotentRequest request, ILogger logger)
        where TContent : notnull
    {
        var store = context.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        var record = await store.FindAsync(request.Scope, request.Caller, request.Key, context.OperationCancelled).ConfigureAwait(false);

        // A different request sent with the same key is not answered with this one's result.
        if (record is null || !string.Equals(record.RequestHash, request.RequestHash, StringComparison.Ordinal))
        {
            return null;
        }

        var result = RebuildIdempotentResult<TContent>(context, record);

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
    /// <see cref="NoResultOperationResult"/>; any other answer (a 404, a 409, a redirect) is not recorded, and a repeat of
    /// it runs again. The content is written with the app's serializer before the link step, so it holds no links.
    /// </para>
    /// <para>
    /// A resource event's result is refused, before the save: a record cannot yet hold one, and a change committed
    /// without its record would be made again by a repeat.
    /// </para>
    /// </remarks>
    /// <param name="context">The operation's context.</param>
    /// <param name="request">The request, from <see cref="CreateIdempotentRequest"/>.</param>
    /// <param name="result">The handler's successful result.</param>
    /// <exception cref="NotSupportedException">The result is a resource event's.</exception>
    public static void AddIdempotencyRecord(ApiOperationContext context, IdempotentRequest request, OperationResult result)
    {
        int statusCode;
        object? content = null;
        Dictionary<string, string>? headers = null;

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
                    headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var (name, values) in ok.Headers)
                    {
                        headers[name] = values.ToString();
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
                break;

            case NoResultOperationResult:
                statusCode = 200;
                break;

            case ResourceEventResult or IDeferredResourceEventResult or KeyOnlyResourceEventResult or ResourceEvent:
                throw new NotSupportedException(
                    $"{context.Descriptor.Name} answered with a {result.GetType().Name}, which an idempotency record cannot hold, so "
                    + "the request is refused before its unit of work is saved rather than committed with no record to answer a "
                    + "repeat of it from.");

            default:
                return;
        }

        var now = (context.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        context.ServiceProvider.GetRequiredService<IIdempotencyStore>().Add(new IdempotencyRecord
        {
            Id = IdempotencyRecord.CreateId(request.Scope, request.Caller, request.Key),
            RequestHash = request.RequestHash,
            StatusCode = statusCode,
            Headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Content = content is null ? null : JsonSerializer.Serialize(content, GetIdempotencyTypeInfo(context, content.GetType())),
            CreatedAt = now,
            ExpiresAt = now + _idempotencyRetention,
        });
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
                400 => StatusCodeResult.BadRequest.Instance,
                501 => StatusCodeResult.NotImplemented.Instance,
                503 => StatusCodeResult.ServiceUnavailable.Instance,
                var other => new ReplayedStatusCodeResult(other),
            };
        }

        var content = (TContent)JsonSerializer.Deserialize(record.Content, GetIdempotencyTypeInfo(context, typeof(TContent)))!;

        switch (record.StatusCode)
        {
            case 200:
                var ok = new OkResult<TContent>(content);

                foreach (var (name, value) in record.Headers)
                {
                    ok.Headers[name] = value;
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
        var typeInfo = GetIdempotencyTypeInfo(context, operation.GetType());
        var unhashed = GetUnhashedJsonNames(context.Descriptor, typeInfo, keyPropertyName);

        using var document = JsonSerializer.SerializeToDocument(operation, typeInfo);
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!unhashed.Contains(property.Name))
                    {
                        property.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }
            else
            {
                document.RootElement.WriteTo(writer);
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    /// <summary>
    /// The JSON names of the operation's key property and of the properties its binding fills from the caller's auth
    /// context (as <see cref="OperationPropertyOwnershipFeatureData"/> records them, a route value winning over the auth
    /// context), none of which is hashed.
    /// </summary>
    private static HashSet<string> GetUnhashedJsonNames(ApiOperationDescriptor descriptor, JsonTypeInfo typeInfo, string keyPropertyName)
    {
        var unhashed = new HashSet<string>(StringComparer.Ordinal) { keyPropertyName };

        if (descriptor.TryGetFeatureData<OperationPropertyOwnershipFeatureData>(out var ownership))
        {
            foreach (var entry in ownership.Entries)
            {
                if (entry.Source == PropertyBindingSource.AuthContext)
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
