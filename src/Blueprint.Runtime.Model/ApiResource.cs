using System.ComponentModel;
using System.Text.Json.Serialization;
using Blueprint.Model.Attributes;

namespace Blueprint.Model;

/// <summary>
/// An ApiResource that can be returned from an operation that has a standard format
/// to be consumed by clients, including resource type ($object), links ($links) and whether this
/// represents a 'partial' response ($partial).
/// </summary>
public abstract class ApiResource : ILinkableResource, IHaveResourceKey
{
    private readonly Dictionary<string, Link> _links = new(5);

    /// <summary>
    /// The links this resource was read with, never changed after, so that resources it is copied onto can share it. One is
    /// still in <see cref="_links"/>, unreplaced, when the very same instance is.
    /// </summary>
    private Dictionary<string, Link>? _readLinks;

    /// <summary>
    /// The object type of this resource, used to indicate to clients what they
    /// are dealing with (i.e. 'user', 'account', 'group').
    /// </summary>
    /// <remarks>
    /// Override in derived classes to supply a static string for zero-allocation serialization;
    /// the default implementation derives the name at runtime from the concrete type via
    /// <see cref="GetTypeName"/>.
    /// Derived classes may also assign this property in their constructor to override the default.
    /// The summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonPropertyName("$object")]
    public virtual string Object
    {
        get => this._object ?? GetTypeName(this.GetType());
        protected set => this._object = value;
    }

    private string? _object;

    /// <summary>
    /// Gets the links on this resource: those read from its JSON, whose hrefs name the host that wrote them, and those added
    /// in this process with <see cref="AddLink"/>, which replace one that was read under the same rel.
    /// </summary>
    /// <remarks>
    /// Only the links added in this process are written to JSON (<see cref="SerializedLinks"/>). To pass on a link that was
    /// read from another service, add it: <c>resource.AddLink("download", resource.Links["download"])</c>.
    /// </remarks>
    [DoNotCompare]
    [JsonIgnore]
    public IDictionary<string, Link> Links => this._links;

    /// <summary>
    /// The links for this resource, other endpoints that apply to this resource
    /// in it's current state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What the serializer reads and writes as <c>$links</c>; code uses <see cref="Links"/> and <see cref="AddLink"/>. Reading
    /// puts every link into <see cref="Links"/>. Writing leaves out each link that was read and not replaced, so a host
    /// that answers with a resource it read from another service, wherever it sits in the response, never sends that
    /// service's hrefs.
    /// </para>
    /// <para>
    /// Public because a consumer's source-generated <see cref="JsonSerializerContext"/> silently leaves out a property it
    /// cannot access. A request body does not carry links, so the property is documented as read-only.
    /// </para>
    /// <para>
    /// The summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </para>
    /// </remarks>
    [DoNotCompare]
    [EditorBrowsable(EditorBrowsableState.Never)]
    [ReadOnly(true)]
    [JsonPropertyName("$links")]
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Replace)]
    public IDictionary<string, Link> SerializedLinks
    {
        get => this._readLinks is { Count: > 0 } && this._links.Any(this.IsReadLink)
            ? this._links.Where(l => !this.IsReadLink(l)).ToDictionary(StringComparer.Ordinal)
            : this._links;

        set
        {
            // "$links": null says no more than leaving it out does.
            if (value is not null)
            {
                this.SetReadLinks(new Dictionary<string, Link>(value, StringComparer.Ordinal));
            }
        }
    }

    /// <summary>
    /// Gets the rels of the <c>$links</c> this resource was read with: empty when it was read with none (<c>{}</c>), and
    /// <see langword="null"/> when it had no <c>$links</c>, or was made in this process. A gateway's links to the operations
    /// it forwards are gated on it, as the service that wrote the resource wrote only the links its own checks showed.
    /// </summary>
    /// <remarks>
    /// Fixed once read: adding a link changes what is written, never what was read, so each gated link of a resource is
    /// decided on the same rels.
    /// </remarks>
    internal IReadOnlyCollection<string>? ReadRels => this._readLinks?.Keys;

    /// <summary>
    /// Gets the links this resource was read with, or <see langword="null"/> as <see cref="ReadRels"/> is: what an
    /// idempotency record keeps as its <c>$links</c>, for a replay to read back.
    /// </summary>
    internal IDictionary<string, Link>? ReadLinks => this._readLinks;

    /// <summary>
    /// Gets the stable key used when link generation needs to identify this resource instance in URLs.
    /// </summary>
    [JsonIgnore]
    public virtual string ResourceKey => null!;

    /// <summary>
    /// Gets or sets a value indicating whether or not this resource is 'partial', an indication that not all properties have been
    /// populated for performance reasons and a client should reload from the 'self' link to retrieve all values.
    /// </summary>
    [JsonPropertyName("$partial")]
    public bool IsPartial { get; set; }

    /// <summary>
    /// Returns whether a link with the given rel has already been added to this resource.
    /// </summary>
    /// <param name="rel">The relation to check.</param>
    /// <returns><see langword="true"/> if a link with the given rel exists; otherwise <see langword="false"/>.</returns>
    public bool HasLink(string rel)
    {
        return this._links.ContainsKey(rel);
    }

    /// <summary>
    /// Hands <paramref name="walker"/> the value of each of this resource's properties that may be, or hold, a resource: one
    /// step of a <see cref="ResourceWalker"/>'s walk, which visits this resource itself and goes on down through what is
    /// handed here, so that the host links a resource reached through another as it links the response content.
    /// </summary>
    /// <remarks>
    /// The source generator overrides this for every <c>partial</c> resource that has such a property (one typed as a
    /// resource, a collection or dictionary of them, <see cref="object"/>, or a class that holds one, such as an
    /// <see cref="Expandable{T}"/>), handing over every such property the type has, inherited ones included. A property
    /// the serializer never writes (<c>[JsonIgnore]</c>) is not walked. The base implementation hands over nothing, so the build
    /// fails for a resource holding others that is not <c>partial</c> (BP014), and for a property declared as a deferred
    /// sequence that may hold one (BP015).
    /// </remarks>
    /// <param name="walker">The walker to hand each value to, through <see cref="ResourceWalker.WalkProperty"/>.</param>
    public virtual void WalkChildren(ResourceWalker walker)
    {
    }

    /// <summary>
    /// Derives a conventional resource-type name from a CLR <paramref name="resourceType"/> by removing
    /// <c>ApiResource</c>, then <c>Resource</c>, then <c>DTO</c>, each wherever it occurs in the type's name
    /// (ordinal, case-sensitive), and camelizing what is left. Results are cached per type for zero-allocation
    /// repeated lookups.
    /// </summary>
    /// <remarks>
    /// This is legacy Blueprint's rule (three <c>Replace</c> calls and <c>Camelize</c>), so that the names of resource
    /// events (<c>eventId</c>, <c>resourceObject</c>) are the ones its clients were written against: a
    /// <c>FooApiResourceBar</c> is <c>fooBar</c>. Camelizing raises the character at the start and after each underscore,
    /// removing the underscore, then lowers the first character. A name that is nothing but markers, which legacy threw
    /// on, is camelized as it is.
    /// </remarks>
    /// <param name="resourceType">The CLR type to derive the name from.</param>
    /// <returns>A camelCase type name suitable for API serialization (e.g. <c>"tenant"</c> from <c>TenantApiResource</c>).</returns>
    public static string GetTypeName(Type resourceType)
    {
        ArgumentNullException.ThrowIfNull(resourceType);

        return _typeNameCache.GetOrAdd(resourceType, static t =>
        {
            var name = t.Name
                .Replace("ApiResource", string.Empty, StringComparison.Ordinal)
                .Replace("Resource", string.Empty, StringComparison.Ordinal)
                .Replace("DTO", string.Empty, StringComparison.Ordinal);

            var pascal = _pascalizeUnderscores.Replace(name.Length > 0 ? name : t.Name, static match => match.Groups[1].Value.ToUpperInvariant());

            return char.ToLowerInvariant(pascal[0]) + pascal[1..];
        });
    }

    private static readonly System.Text.RegularExpressions.Regex _pascalizeUnderscores = new("(?:^|_)(.)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string> _typeNameCache = new();

    /// <summary>
    /// Carries the links <paramref name="source"/> was read with onto this resource, such as the one a hand-written gateway
    /// handler maps it to, so that this resource's links to operations gated with <c>[UpstreamLinks&lt;TInner&gt;]</c> are
    /// decided as <paramref name="source"/>'s would be.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The copied links are readable in <see cref="Links"/> and, as on <paramref name="source"/>, are not written. They replace
    /// any this resource was read with, and are none when <paramref name="source"/> was read with none; links added in this
    /// process are kept. Only the one resource's: one held in either's properties is copied by its own call.
    /// </para>
    /// <para>
    /// A link to a type of the handler's own is gated only by an operation that names the rel it is gated on
    /// (<c>[UpstreamLinks&lt;TInner&gt;(Rel = "…")]</c>), as the upstream operation links only its own types.
    /// </para>
    /// </remarks>
    /// <param name="source">The resource as the upstream service answered it.</param>
    public void CopyReadLinksFrom(ApiResource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        this.SetReadLinks(source._readLinks);
    }

    /// <summary>
    /// Adds a new link with the specific rel (relation) and <see cref="Link"/>
    /// definition, throwing an exception if a different link with the specific relation has already
    /// been added. A link this resource was read with is replaced.
    /// </summary>
    /// <param name="rel">The relation the link has to this resource.</param>
    /// <param name="link">The link to be added.</param>
    /// <exception cref="InvalidOperationException">If a link with the same relation type has already been added.</exception>
    public void AddLink(string rel, Link link)
    {
        // A link that was read is told apart from an added one by its instance, so adding one that was read adds a copy.
        if (this.IsReadLink(new KeyValuePair<string, Link>(rel, link)))
        {
            link = link with { };
        }

        if (this._links.TryGetValue(rel, out var existing))
        {
            if (this.IsReadLink(new KeyValuePair<string, Link>(rel, existing)))
            {
                this._links[rel] = link;

                return;
            }

            // Check if they are equivalent and bail if so, just make this operation idempotent and
            // do not throw exception
            if (existing == link)
            {
                return;
            }

            throw new InvalidOperationException(
                $@"A link with the rel '{rel}' (link href is {link.Href}) has already been added to the API resource of type '{this.GetType().FullName}'. Existing link has href of {existing.Href}.

Ensure that when adding links that no two exist for the same resource type (including the root) with the same rel value.");
        }

        // Allow exception to bubble if link already exists. Allow normal success path to be quicker instead
        // of checking for duplicates (could do so in tests?)
        this._links.Add(rel, link);
    }

    /// <summary>
    /// Returns whether this process has added a link with the given rel, as opposed to having read one.
    /// </summary>
    /// <param name="rel">The relation to check.</param>
    /// <returns><see langword="true"/> if a link with the given rel would be written.</returns>
    internal bool HasOwnLink(string rel)
    {
        return this._links.TryGetValue(rel, out var link) && !this.IsReadLink(new KeyValuePair<string, Link>(rel, link));
    }

    private void SetReadLinks(Dictionary<string, Link>? readLinks)
    {
        foreach (var previous in this._readLinks ?? [])
        {
            if (!this.HasOwnLink(previous.Key))
            {
                this._links.Remove(previous.Key);
            }
        }

        this._readLinks = readLinks;

        foreach (var (rel, link) in readLinks ?? [])
        {
            // A link already added, such as by the resource's constructor, stays.
            this._links.TryAdd(rel, link);
        }
    }

    private bool IsReadLink(KeyValuePair<string, Link> link)
    {
        return this._readLinks is not null
            && this._readLinks.TryGetValue(link.Key, out var read)
            && ReferenceEquals(read, link.Value);
    }
}
