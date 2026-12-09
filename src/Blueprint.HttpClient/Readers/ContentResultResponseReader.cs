using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using Blueprint.Runtime.Exec;

namespace Blueprint.HttpClient.Readers;

/// <summary>
/// Reads a response declared as an <see cref="OkResult{T}"/>, <see cref="CreatedResult{T}"/> or
/// <see cref="AcceptedResult{T}"/>, which the host writes as its content with its own status (200, 201 or 202).
/// </summary>
/// <remarks>
/// Alone or as a member of a <see cref="Blueprint.Model.Results{T1, T2}"/>, a JSON body is the result's content, which is
/// read and wrapped in the result: the host writes the result as its content, never as the wrapper. Read alone, any 2xx with
/// a body is read so; as a member, only the result's own status is claimed.
/// </remarks>
/// <typeparam name="TResult"><see cref="OkResult{T}"/>, <see cref="CreatedResult{T}"/> or <see cref="AcceptedResult{T}"/> of <typeparamref name="TContent"/>.</typeparam>
/// <typeparam name="TContent">The type of the result's content.</typeparam>
public sealed class ContentResultResponseReader<TResult, TContent> : ResponseReader<TResult>
    where TResult : OperationResult
    where TContent : notnull
{
    private readonly int _status;
    private readonly Func<TContent, TResult> _create;

    private readonly JsonTypeInfo<TContent>? _contentTypeInfo;

    /// <summary>
    /// Initialises a new instance of the <see cref="ContentResultResponseReader{TResult, TContent}"/> class.
    /// </summary>
    /// <param name="contentTypeInfo">
    /// The metadata to read the content with, from the transport's options; or <see langword="null"/> to read it with the
    /// transport's options' own.
    /// </param>
    /// <param name="resultTypeInfo">
    /// The metadata of the result itself, which a typed client generated before the content was read alone gives; when
    /// <paramref name="contentTypeInfo"/> is <see langword="null"/>, the content is read with the metadata its options give
    /// <typeparamref name="TContent"/>, so those options still apply. Otherwise unused.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <typeparamref name="TResult"/> is not <see cref="OkResult{T}"/>, <see cref="CreatedResult{T}"/> or
    /// <see cref="AcceptedResult{T}"/> of <typeparamref name="TContent"/>.
    /// </exception>
    public ContentResultResponseReader(JsonTypeInfo<TContent>? contentTypeInfo = null, JsonTypeInfo<TResult>? resultTypeInfo = null)
    {
        this._contentTypeInfo = contentTypeInfo ?? ContentTypeInfoOf(resultTypeInfo);

        if (typeof(TResult) == typeof(OkResult<TContent>))
        {
            this._status = (int)HttpStatusCode.OK;
            this._create = static content => (TResult)(object)new OkResult<TContent>(content);
        }
        else if (typeof(TResult) == typeof(CreatedResult<TContent>))
        {
            this._status = (int)HttpStatusCode.Created;
            this._create = static content => (TResult)(object)new CreatedResult<TContent>(content);
        }
        else if (typeof(TResult) == typeof(AcceptedResult<TContent>))
        {
            this._status = (int)HttpStatusCode.Accepted;
            this._create = static content => (TResult)(object)new AcceptedResult<TContent>(content);
        }
        else
        {
            throw new ArgumentException(
                $"A content result reader reads an OkResult, CreatedResult or AcceptedResult of {typeof(TContent)}, not a {typeof(TResult)}.");
        }
    }

    /// <inheritdoc />
    internal override async ValueTask<TResult> ReadAsync(ResponseReadContext context, CancellationToken cancellationToken)
    {
        if (context.Status == (int)HttpStatusCode.NoContent)
        {
            throw context.CreateNotUnderstoodException();
        }

        var (read, value) = await this.ReadJsonMemberAsync(context, cancellationToken).ConfigureAwait(false);

        return read ? value : throw await context.CreateResponseEmptyExceptionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    internal override bool IsJsonBodyOfStatus(int status)
    {
        return status == this._status;
    }

    /// <inheritdoc />
    internal override async ValueTask<(bool Read, TResult Value)> ReadJsonMemberAsync(ResponseReadContext context, CancellationToken cancellationToken)
    {
        var content = this._contentTypeInfo is null
            ? await context.Response.Content.ReadFromJsonAsync<TContent>(context.JsonOptions, cancellationToken).ConfigureAwait(false)
            : await context.Response.Content.ReadFromJsonAsync(this._contentTypeInfo, cancellationToken).ConfigureAwait(false);

        return content is null ? default : (true, this._create(content));
    }

    /// <summary>
    /// The metadata <paramref name="resultTypeInfo"/>'s options give <typeparamref name="TContent"/>, or
    /// <see langword="null"/> when there are none or they cover no <typeparamref name="TContent"/>, which is then read with the
    /// transport's options' own.
    /// </summary>
    private static JsonTypeInfo<TContent>? ContentTypeInfoOf(JsonTypeInfo<TResult>? resultTypeInfo)
    {
        if (resultTypeInfo is null)
        {
            return null;
        }

        return resultTypeInfo.Options.TryGetTypeInfo(typeof(TContent), out var contentTypeInfo)
            ? contentTypeInfo as JsonTypeInfo<TContent>
            : null;
    }
}
