using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.HttpClient;

/// <summary>
/// Records, as <see cref="ApiResource.UpstreamLinkEvidence"/>, the rels of the <c>$links</c> an upstream wrote and the
/// <c>[BlueprintClient]</c> that read them, on each resource a client's transport reads where the upstream checked links:
/// the content it answered and the items of a collection, as <c>LinkGeneratorHandler.AddLinksAsync</c> walks them on the
/// host. A resource anywhere else, such as one held in a property, was written with <c>"$links":{}</c> whatever its link
/// checkers would say, so records nothing.
/// </summary>
/// <remarks>
/// <para>
/// In two steps. The options the transport reads with (<see cref="GetOptions"/>) keep, on every resource read, the rels of its
/// <c>$links</c>, or none when it had no <c>$links</c>, as <see cref="ApiResource.PendingUpstreamRels"/>. Once the response is
/// read, <see cref="Commit{T}"/> walks what the host linked and makes those rels the client's evidence.
/// </para>
/// <para>
/// The options are a copy of the transport's own, with a resolver ahead of their chain that gives each resource type the
/// metadata the chain gives it, changed to read <c>$links</c> by its keys alone (its links are never read, so a link in any
/// shape cannot fail the read). Every other type is left to the chain, and nothing is written differently.
/// <see cref="ApiResource.Links"/> is still never read from JSON.
/// </para>
/// <para>
/// A copy, not the options themselves, because they are the container's one instance, which a gateway's host also reads
/// request bodies and describes its OpenAPI document with: its document must still describe <c>$links</c> as never read. A
/// resource type with a converter of its own is read by that converter, so records nothing.
/// </para>
/// </remarks>
internal static class UpstreamLinkCapture
{
    /// <summary>
    /// The options made from each options instance, so that a client's plan is made once. Keyed weakly, so the options do not
    /// outlive their users.
    /// </summary>
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> _readingOptions = new();

    /// <summary>
    /// Gets the options the transport of a <c>[BlueprintClient]</c> reads and writes with, made from
    /// <paramref name="options"/> once.
    /// </summary>
    /// <param name="options">The transport's own options, which are locked if no call has yet locked them.</param>
    /// <returns>The options, read-only.</returns>
    internal static JsonSerializerOptions GetOptions(JsonSerializerOptions options)
    {
        if (!options.IsReadOnly)
        {
            // As the first call would lock them (BlueprintHttpClient.ResolveTypeInfo), so their chain is the one copied.
            options.MakeReadOnly(populateMissingResolver: true);
        }

        return _readingOptions.TryGetValue(options, out var made)
            ? made
            : _readingOptions.GetValue(options, CreateOptions);
    }

    /// <summary>
    /// Makes the rels a response read with <see cref="GetOptions"/> carried the evidence of <paramref name="client"/>, on each
    /// resource the upstream checked links on: the content of what it answered, as <c>LinkGeneratorHandler.AddLinksAsync</c>
    /// takes it, and that content's collection items as it walks them.
    /// </summary>
    /// <typeparam name="T">The type the response was read as.</typeparam>
    /// <param name="result">The response, as read.</param>
    /// <param name="status">The response's status.</param>
    /// <param name="client">The <c>[BlueprintClient]</c> class whose transport read it.</param>
    internal static void Commit<T>(T result, HttpStatusCode status, Type client)
    {
        // What a host links: an OkResult's, CreatedResult's or AcceptedResult's content, and a resource event's, never a
        // NotFoundResult's. A value read as itself is the content of the result its status stands for.
        var (content, emptyIsEvidence) = (UnionMember<T>.Get is { } member ? member(result) : result) switch
        {
            OkResult ok => (ok.Content, true),
            CreatedResult created => (created.Content, false),
            AcceptedResult accepted => (accepted.Content, false),
            ResourceEventResult resourceEventResult => (resourceEventResult.Content, true),
            ResourceEvent resourceEvent => (resourceEvent.Data, true),
            OperationResult => (null, false),
            var value => status switch
            {
                HttpStatusCode.OK => (value, true),
                HttpStatusCode.Created or HttpStatusCode.Accepted => (value, false),
                _ => ((object?)null, false),
            },
        };

        if (content is not null)
        {
            Walk(content, client, emptyIsEvidence);
        }
    }

    /// <summary>
    /// Walks a resource as <c>LinkGeneratorHandler.AddResourceLinksAsync</c> does: the resource, then a collection's items,
    /// each walked the same way, until the first that is neither a resource nor a collection.
    /// </summary>
    /// <param name="resource">The resource or collection.</param>
    /// <param name="client">The <c>[BlueprintClient]</c> class whose transport read it.</param>
    /// <param name="emptyIsEvidence">
    /// Whether a resource with no rels is evidence that the host hid them all. Not so for a <see cref="CreatedResult"/>'s or
    /// <see cref="AcceptedResult"/>'s content: a host on a Blueprint before #262 wrote that with <c>"$links":{}</c> without
    /// checking any link, and nothing in the response tells the two apart. A rel there shows that the host did check.
    /// </param>
    private static void Walk(object resource, Type client, bool emptyIsEvidence)
    {
        if (resource is ApiResource { PendingUpstreamRels: { } rels } apiResource && (emptyIsEvidence || rels.Any()))
        {
            apiResource.UpstreamLinkEvidence = new UpstreamLinkEvidence(client, rels);
            apiResource.PendingUpstreamRels = null;
        }

        var items = resource is IApiResourceCollection collection ? collection.GetEnumerable() : resource as IEnumerable<object>;

        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item is not (ILinkableResource or IApiResourceCollection))
            {
                break;
            }

            Walk(item, client, emptyIsEvidence);
        }
    }

    private static object? GetMember<T1, T2>(Results<T1, T2> union)
        where T1 : notnull
        where T2 : notnull
    {
        return union.IsT1 ? union.AsT1 : union.IsT2 ? union.AsT2 : null;
    }

    private static JsonSerializerOptions CreateOptions(JsonSerializerOptions options)
    {
        var made = new JsonSerializerOptions(options);

        // Ahead of the chain, which is kept as it is: what the options' own chain gives a type is what is read and written.
        made.TypeInfoResolverChain.Insert(0, new ResourceResolver(JsonTypeInfoResolver.Combine([.. options.TypeInfoResolverChain])));
        made.MakeReadOnly();

        return made;
    }

    /// <summary>
    /// Gets the member a <see cref="Results{T1, T2}"/> holds, which is what a host answered, for a <typeparamref name="T"/>
    /// that is one; <see langword="null"/> for any other type. Made once for each type, by reflection, as
    /// <c>ForwardResponseReaders</c> makes its readers of a union.
    /// </summary>
    /// <typeparam name="T">The type a response was read as.</typeparam>
    private static class UnionMember<T>
    {
        /// <summary>
        /// The accessor of the member, or <see langword="null"/> when <typeparamref name="T"/> is not a union.
        /// </summary>
        internal static readonly Func<T, object?>? Get = Create();

        private static Func<T, object?>? Create()
        {
            var type = typeof(T);

            return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Results<,>)
                ? typeof(UpstreamLinkCapture).GetMethod(nameof(GetMember), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(type.GetGenericArguments())
                    .CreateDelegate<Func<T, object?>>()
                : null;
        }
    }

    /// <summary>
    /// Gives each <see cref="ApiResource"/> type the metadata the transport's chain gives it, changed to keep the rels of its
    /// <c>$links</c> as <see cref="ApiResource.PendingUpstreamRels"/>; no other type.
    /// </summary>
    private sealed class ResourceResolver : IJsonTypeInfoResolver
    {
        private readonly IJsonTypeInfoResolver _chain;

        /// <summary>
        /// Initialises a new instance of the <see cref="ResourceResolver"/> class.
        /// </summary>
        /// <param name="chain">The transport's own chain, which gives each type its metadata.</param>
        internal ResourceResolver(IJsonTypeInfoResolver chain)
        {
            this._chain = chain;
        }

        /// <inheritdoc />
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (!typeof(ApiResource).IsAssignableFrom(type))
            {
                return null;
            }

            var typeInfo = this._chain.GetTypeInfo(type, options);

            if (typeInfo is { Kind: JsonTypeInfoKind.Object })
            {
                KeepRels(typeInfo);
            }

            return typeInfo;
        }

        private static void KeepRels(JsonTypeInfo typeInfo)
        {
            foreach (var property in typeInfo.Properties)
            {
                if (property.DeclaringType != typeof(ApiResource) || property.PropertyType != typeof(IDictionary<string, Link>))
                {
                    continue;
                }

                // Read only for its rels: ApiResource.Links has no setter, and is not given one.
                property.CustomConverter = RelsConverter.Instance;
                property.IsSetNullable = true;
                property.Set = static (resource, links) => ((ApiResource)resource).PendingUpstreamRels = links is IDictionary<string, Link> { Count: > 0 } rels
                    ? [.. rels.Keys]
                    : [];
            }

            // A resource with no $links had none written on it. Kept before the type's own callback runs.
            var onDeserialized = typeInfo.OnDeserialized;

            typeInfo.OnDeserialized = onDeserialized is null
                ? static resource => ((ApiResource)resource).PendingUpstreamRels ??= []
                : resource =>
                {
                    ((ApiResource)resource).PendingUpstreamRels ??= [];
                    onDeserialized(resource);
                };
        }
    }

    /// <summary>
    /// Reads <c>$links</c> by its keys alone, skipping each link, and writes it as the options' own metadata for it does.
    /// </summary>
    private sealed class RelsConverter : JsonConverter<IDictionary<string, Link>>
    {
        /// <summary>
        /// The one instance, which holds nothing a read or a write changes.
        /// </summary>
        internal static readonly RelsConverter Instance = new();

        /// <summary>
        /// What each rel read is mapped to: only the keys are ever read, by <see cref="ResourceResolver"/>.
        /// </summary>
        private static readonly Link _unread = new() { Href = string.Empty };

        /// <inheritdoc />
        /// <remarks>
        /// A body read in more than one buffer reaches a converter with a reader not on its final block, where
        /// <see cref="Utf8JsonReader.Skip"/> throws even with the value there: the serializer reads all of a converter's value
        /// ahead of calling it, so the reader is only ever advanced in ways that cannot run short of it, and a step that does
        /// fails the read rather than recording the rels read so far.
        /// </remarks>
        public override IDictionary<string, Link> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var rels = new Dictionary<string, Link>(StringComparer.Ordinal);

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                // Not links at all: none were written.
                SkipValue(ref reader);

                return rels;
            }

            for (ReadToken(ref reader); reader.TokenType != JsonTokenType.EndObject; ReadToken(ref reader))
            {
                var rel = reader.GetString()!;

                ReadToken(ref reader);
                SkipValue(ref reader);
                rels[rel] = _unread;
            }

            return rels;
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, IDictionary<string, Link> value, JsonSerializerOptions options)
        {
            JsonSerializer.Serialize(writer, value, (JsonTypeInfo<IDictionary<string, Link>>)options.GetTypeInfo(typeof(IDictionary<string, Link>)));
        }

        private static void ReadToken(ref Utf8JsonReader reader)
        {
            if (!reader.Read())
            {
                throw new JsonException("$links ended before it was read whole.");
            }
        }

        private static void SkipValue(ref Utf8JsonReader reader)
        {
            if (!reader.TrySkip())
            {
                throw new JsonException("A link in $links ended before it was read whole.");
            }
        }
    }
}
