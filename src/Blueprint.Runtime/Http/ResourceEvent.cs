using System.Text.Json.Serialization;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.Http;

/// <summary>
/// Represents an event that has happened within an API resulting in the modification, creation, or
/// deletion of an API resource. Handlers return instances of <see cref="ResourceEvent{TResource}"/>
/// (or the convenience subclasses <see cref="ResourceCreated{TResource}"/>,
/// <see cref="ResourceUpdated{TResource}"/>, <see cref="ResourceDeleted{TResource}"/>) as their
/// operation result and the framework translates them into appropriate HTTP responses.
/// </summary>
public class ResourceEvent : OperationResult
{

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceEvent"/> class with an inline resource body.
    /// </summary>
    /// <param name="changeType">The type of change.</param>
    /// <param name="eventId">The id of this specific event.</param>
    /// <param name="data">The API resource this event applies to.</param>
    [JsonConstructor]
    public ResourceEvent(ResourceEventChangeType changeType, string eventId, object data)
    {
        ArgumentNullException.ThrowIfNull(data);

        this.ChangeType = changeType;
        this.EventId = eventId;
        this.ResourceType = data.GetType();
        this.ResourceObject = GetResourceTypeName(this.ResourceType);
        this.Data = data;
        this.Created = new DateTimeOffset(SystemTime.UtcNow, TimeSpan.Zero);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceEvent"/> class with no resource body, whose href is made from
    /// the URL it is given.
    /// </summary>
    /// <param name="changeType">The type of change.</param>
    /// <param name="eventId">The id of this specific event.</param>
    /// <param name="resourceType">The type of resource that has been modified.</param>
    /// <param name="givenHref">The URL the event's href is made from.</param>
    internal ResourceEvent(ResourceEventChangeType changeType, string eventId, Type resourceType, GivenResourceEventHref givenHref)
    {
        this.ChangeType = changeType;
        this.EventId = eventId;
        this.ResourceType = resourceType;
        this.ResourceObject = GetResourceTypeName(resourceType);
        this.GivenHref = givenHref;
        this.Created = new DateTimeOffset(SystemTime.UtcNow, TimeSpan.Zero);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceEvent"/> class that has no state but its field initialisers
    /// (an empty <see cref="Metadata"/> and <see cref="SecureData"/>), for <c>BlueprintHttpClient</c> to read an event the
    /// host wrote into: every other member, <see cref="Created"/> included, is left for the wire to set, as on the
    /// uninitialised instance legacy's converter read one into.
    /// </summary>
    internal ResourceEvent()
    {
        // Null until read, as on an uninitialised instance; the reader sets them from the wire.
        this.EventId = null!;
        this.ResourceObject = null!;
        this.ResourceType = null!;
    }

    /// <summary>
    /// Gets the object of this 'resource', which is "event".
    /// </summary>
    /// <remarks>
    /// Mirrors the <c>$object</c> convention used by <see cref="ApiResource"/> to let clients identify the shape of the JSON
    /// payload without inspecting every property. The summary is legacy Blueprint's, which the OpenAPI document describes
    /// the property with.
    /// </remarks>
    [JsonPropertyName("$object")]
    [JsonInclude]
    public string Object => "event";

    /// <summary>
    /// Gets the id of this event, for example 'timeEntry.updated' or 'account.approvals.enabled'.
    /// </summary>
    /// <remarks>
    /// The id is a dot-delimited string with the first part being the resource type and the remainder identifying the
    /// specific event. The summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonInclude]
    public string EventId { get; internal set; }

    /// <summary>
    /// Gets the change type of this event, indicating whether the resource was created, updated or deleted.
    /// </summary>
    [JsonInclude]
    public ResourceEventChangeType ChangeType { get; internal set; }

    /// <summary>
    /// Gets the created date of this event.
    /// </summary>
    [JsonInclude]
    public DateTimeOffset Created { get; internal set; }

    /// <summary>
    /// Gets the type of resource represented.
    /// </summary>
    /// <remarks>
    /// The type-name token of the resource (for example <c>"user"</c>, <c>"template"</c>). The summary is legacy
    /// Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonInclude]
    public string ResourceObject { get; internal set; }

    /// <summary>
    /// Gets or sets the href of the resource this event represents, populated by the framework from the resource type's
    /// self link and the event's data, or from the URL a deleted event was given.
    /// </summary>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Href { get; set; }

    /// <summary>
    /// Gets or sets the payload of this event — the actual resource that this represents.
    /// </summary>
    /// <remarks>
    /// It is <see langword="null"/> when the handler gave none, as for a deleted event made from a URL
    /// (<see cref="ResourceDeleted{TResource}.ForHref"/>). Such an event is written with no <c>data</c> key, as legacy
    /// Blueprint wrote it (Signature365 <c>8b40ecc961</c>, <c>Blueprint.Http/ResourceEvent.cs:122</c>,
    /// <c>NullValueHandling.Ignore</c>, and <c>JsonConverterFactoryForResourceEventOfT.cs</c>, which wrote it only when it
    /// was not null).
    /// </remarks>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Data { get; set; }

    /// <summary>
    /// Gets or sets a dictionary of previous values, used to identify what has actually changed
    /// between two resources, keyed on the property name with the previous value of the resource
    /// being the value.
    /// </summary>
    /// <remarks>
    /// The summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, object>? ChangedValues { get; set; }

    /// <summary>
    /// Gets the metadata dictionary of this resource event, a simple bag of key value pairs
    /// of useful information that can be stored free-form against an event.
    /// </summary>
    /// <remarks>
    /// It may be persisted (for example for auditing). It begins empty, as legacy Blueprint's did (Signature365
    /// <c>8b40ecc961</c>, <c>Blueprint.Http/ResourceEvent.cs:140</c>), so every event is written with it. For a command's
    /// event the generated pipeline adds the user's and the request's metadata, as legacy's <c>ResourceEventHandler</c> did.
    /// The summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, object> Metadata { get; internal set; } = new Dictionary<string, object>();

    /// <summary>
    /// Gets a dictionary of security-related data that will NOT be persisted anywhere.
    /// </summary>
    /// <remarks>
    /// It begins empty, as legacy Blueprint's did (<c>ResourceEvent.cs:146</c>), so every event is written with it. The
    /// summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, object> SecureData { get; internal set; } = new Dictionary<string, object>();

    /// <summary>
    /// Gets or sets the correlation id for this event, which can be used to tie it back to
    /// the initial request that resulted in an event.
    /// </summary>
    /// <remarks>
    /// The summary is legacy Blueprint's, which the OpenAPI document describes the property with.
    /// </remarks>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; set; }

    /// <summary>
    /// Gets or sets the operation that triggered the generation of this resource event.
    /// </summary>
    [JsonIgnore]
    public object? Operation { get; set; }

    /// <summary>
    /// The CLR type of the resource this event represents.
    /// </summary>
    [JsonIgnore]
    internal Type ResourceType { get; set; }

    /// <summary>
    /// Gets the URL the event was given for its href, or <see langword="null"/> when it was given none and the framework
    /// makes the href from its self link.
    /// </summary>
    /// <remarks>
    /// It is kept apart from <see cref="Href"/>, which the framework replaces whatever is there: a gateway must not send on
    /// the href its inner service's event came with. It can be relative, so it is never written or audited itself.
    /// </remarks>
    [JsonIgnore]
    internal GivenResourceEventHref? GivenHref { get; }

    /// <summary>
    /// Derives a conventional resource-type name from a <see cref="Type"/>, removing the markers
    /// (<c>ApiResource</c>, <c>Resource</c>, <c>DTO</c>) wherever they occur and camelCasing the result.
    /// Delegates to <see cref="ApiResource.GetTypeName"/> for the canonical, cached implementation.
    /// </summary>
    /// <param name="resourceType">The CLR type to derive the resource name from.</param>
    /// <returns>The camelCased resource type name (e.g. <c>"tenant"</c> from <c>TenantApiResource</c>).</returns>
    public static string GetResourceTypeName(Type resourceType)
    {
        return ApiResource.GetTypeName(resourceType);
    }

    /// <summary>
    /// Adds the given key-value pair to this event's <see cref="Metadata"/> dictionary.
    /// </summary>
    /// <param name="key">The key of the item to add.</param>
    /// <param name="value">The value of the item to add.</param>
    /// <returns>This <see cref="ResourceEvent"/> to support further chaining.</returns>
    public ResourceEvent WithMetadata(string key, object value)
    {
        this.Metadata[key] = value;
        return this;
    }

    /// <summary>
    /// Adds the given key-value pair to this event's <see cref="SecureData"/> dictionary,
    /// which must not be persisted.
    /// </summary>
    /// <param name="key">The key of the item to add.</param>
    /// <param name="value">The value of the item to add.</param>
    /// <returns>This <see cref="ResourceEvent"/> to support further chaining.</returns>
    public ResourceEvent WithSecureData(string key, object value)
    {
        this.SecureData[key] = value;
        return this;
    }

    /// <inheritdoc />
    public override Task ExecuteAsync(ApiOperationContext context)
    {
        throw new NotSupportedException(
            "ResourceEvent must be translated by a host-specific result executor (e.g. HttpOperationResultExecutor) instead of self-executing.");
    }
}

/// <summary>
/// A typed subclass of <see cref="ResourceEvent"/> that redefines the Data type to
/// be of a specific type, useful for better type safety when dealing with events throughout the code
/// base.
/// </summary>
/// <remarks>
/// It provides strongly-typed access to the resource payload via <see cref="Data"/>. The summary is legacy Blueprint's,
/// which the OpenAPI document describes a resource event envelope with.
/// </remarks>
/// <typeparam name="TResource">The type of API resource contained within the event.</typeparam>
public class ResourceEvent<TResource> : ResourceEvent
    where TResource : ApiResource
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceEvent{TResource}"/> class with an
    /// inline resource body.
    /// </summary>
    /// <param name="changeType">The type of change.</param>
    /// <param name="eventId">The specific event type.</param>
    /// <param name="data">The resource this event is for.</param>
    [JsonConstructor]
    public ResourceEvent(
        ResourceEventChangeType changeType,
        string eventId,
        TResource data)
        : base(changeType, eventId, data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceEvent{TResource}"/> class with no resource body, whose href is
    /// made from the URL it is given.
    /// </summary>
    /// <param name="changeType">The type of change.</param>
    /// <param name="eventId">The specific event type.</param>
    /// <param name="givenHref">The URL the event's href is made from.</param>
    internal ResourceEvent(ResourceEventChangeType changeType, string eventId, GivenResourceEventHref givenHref)
        : base(changeType, eventId, typeof(TResource), givenHref)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceEvent{TResource}"/> class that has no state but its field
    /// initialisers, for <c>BlueprintHttpClient</c> to read an event the host wrote into, as the base
    /// <see cref="Blueprint.Http.ResourceEvent"/>'s internal constructor describes.
    /// </summary>
    internal ResourceEvent()
    {
    }

    /// <summary>
    /// Gets or sets the strongly-typed resource payload.
    /// Shadows <see cref="ResourceEvent.Data"/> so that STJ can bind the <see cref="JsonConstructorAttribute"/>
    /// parameter during deserialization while still serializing as the concrete <typeparamref name="TResource"/>.
    /// </summary>
    /// <remarks>
    /// System.Text.Json writes this property, not the one it hides, for an event declared as this type or a subclass, so it
    /// carries the same condition: a <see langword="null"/> payload is written with no <c>data</c> key, as legacy wrote it.
    /// </remarks>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public new TResource? Data
    {
        get => (TResource?)base.Data;
        set => base.Data = value;
    }

    /// <summary>
    /// Creates a fully-qualified event id by combining the resource type name with the given sub-id.
    /// For example <c>CreateId("created")</c> on a <c>UserApiResource</c> produces <c>"user.created"</c>.
    /// </summary>
    /// <param name="eventSubId">The sub-ID unique within this resource's event namespace.</param>
    /// <returns>A fully-qualified event id.</returns>
    public static string CreateId(string eventSubId)
    {
        return GetResourceTypeName(typeof(TResource)) + "." + eventSubId;
    }

    /// <summary>
    /// Adds the given key-value pair to this event's <see cref="ResourceEvent.Metadata"/> dictionary.
    /// </summary>
    /// <param name="key">The key of the item to add.</param>
    /// <param name="value">The value of the item to add.</param>
    /// <returns>This <see cref="ResourceEvent{TResource}"/> to support further chaining.</returns>
    public new ResourceEvent<TResource> WithMetadata(string key, object value)
    {
        base.WithMetadata(key, value);
        return this;
    }

    /// <summary>
    /// Adds the given key-value pair to this event's <see cref="ResourceEvent.SecureData"/> dictionary.
    /// </summary>
    /// <param name="key">The key of the item to add.</param>
    /// <param name="value">The value of the item to add.</param>
    /// <returns>This <see cref="ResourceEvent{TResource}"/> to support further chaining.</returns>
    public new ResourceEvent<TResource> WithSecureData(string key, object value)
    {
        base.WithSecureData(key, value);
        return this;
    }
}

/// <summary>
/// A <see cref="ResourceEvent{TResource}"/> pre-configured with change type
/// <see cref="ResourceEventChangeType.Created"/>.
/// </summary>
/// <typeparam name="TResource">The type of API resource contained within the event.</typeparam>
public class ResourceCreated<TResource> : ResourceEvent<TResource>
    where TResource : ApiResource
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceCreated{TResource}"/> class with an inline
    /// resource body and the default event sub-id.
    /// </summary>
    /// <param name="data">The resource this event is for.</param>
    public ResourceCreated(TResource data)
        : base(ResourceEventChangeType.Created, CreateId("created"), data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceCreated{TResource}"/> class with an inline
    /// resource body and a custom event sub-id.
    /// </summary>
    /// <param name="eventSubId">The event sub-id.</param>
    /// <param name="data">The resource this event is for.</param>
    [JsonConstructor]
    public ResourceCreated(string eventSubId, TResource data)
        : base(ResourceEventChangeType.Created, CreateId(eventSubId), data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceCreated{TResource}"/> class that has no state but its field
    /// initialisers, not even its change type, for <c>BlueprintHttpClient</c> to read an event the host wrote into, as the
    /// base <see cref="Blueprint.Http.ResourceEvent"/>'s internal constructor describes.
    /// </summary>
    internal ResourceCreated()
    {
    }
}

/// <summary>
/// A <see cref="ResourceEvent{TResource}"/> pre-configured with change type
/// <see cref="ResourceEventChangeType.Updated"/>.
/// </summary>
/// <typeparam name="TResource">The type of API resource contained within the event.</typeparam>
public class ResourceUpdated<TResource> : ResourceEvent<TResource>
    where TResource : ApiResource
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceUpdated{TResource}"/> class with an inline
    /// resource body and the default event sub-id.
    /// </summary>
    /// <param name="data">The resource this event is for.</param>
    public ResourceUpdated(TResource data)
        : base(ResourceEventChangeType.Updated, CreateId("updated"), data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceUpdated{TResource}"/> class with an inline
    /// resource body and a custom event sub-id.
    /// </summary>
    /// <param name="eventSubId">The event sub-id.</param>
    /// <param name="data">The resource this event is for.</param>
    [JsonConstructor]
    public ResourceUpdated(string eventSubId, TResource data)
        : base(ResourceEventChangeType.Updated, CreateId(eventSubId), data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceUpdated{TResource}"/> class that has no state but its field
    /// initialisers, not even its change type, for <c>BlueprintHttpClient</c> to read an event the host wrote into, as the
    /// base <see cref="Blueprint.Http.ResourceEvent"/>'s internal constructor describes.
    /// </summary>
    internal ResourceUpdated()
    {
    }
}

/// <summary>
/// A <see cref="ResourceEvent{TResource}"/> pre-configured with change type
/// <see cref="ResourceEventChangeType.Deleted"/>.
/// </summary>
/// <typeparam name="TResource">The type of API resource contained within the event.</typeparam>
public class ResourceDeleted<TResource> : ResourceEvent<TResource>
    where TResource : ApiResource
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceDeleted{TResource}"/> class with an inline
    /// resource body and the default event sub-id.
    /// </summary>
    /// <param name="data">The resource this event is for.</param>
    public ResourceDeleted(TResource data)
        : base(ResourceEventChangeType.Deleted, CreateId("deleted"), data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceDeleted{TResource}"/> class with an inline
    /// resource body and a custom event sub-id.
    /// </summary>
    /// <param name="eventSubId">The event sub-id.</param>
    /// <param name="data">The resource this event is for.</param>
    [JsonConstructor]
    public ResourceDeleted(string eventSubId, TResource data)
        : base(ResourceEventChangeType.Deleted, CreateId(eventSubId), data)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceDeleted{TResource}"/> class that has no state but its field
    /// initialisers, not even its change type, for <c>BlueprintHttpClient</c> to read an event the host wrote into, as the
    /// base <see cref="Blueprint.Http.ResourceEvent"/>'s internal constructor describes.
    /// </summary>
    internal ResourceDeleted()
    {
    }

    private ResourceDeleted(GivenResourceEventHref givenHref)
        : base(ResourceEventChangeType.Deleted, CreateId("deleted"), givenHref)
    {
    }

    /// <summary>
    /// Makes a deleted event that carries no resource, with the default event sub-id of <c>deleted</c> and an href made from
    /// the given URL.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Give it the URL generated on the GET query that holds the resource's self link, with every route property filled in:
    /// <c>ResourceDeleted&lt;UserApiResource&gt;.ForHref(GetUserQuery.Http.BuildUrl(new GetUserQuery { Id = this.Id }))</c>.
    /// A query that uses the name <c>Http</c> for something of its own has no generated <c>BuildUrl</c>: give the URL
    /// <see cref="IApiLinkGenerator.CreateUrl(object)"/> makes for it instead.
    /// </para>
    /// <para>
    /// A URL that starts with <c>http://</c> or <c>https://</c> becomes the event's <see cref="ResourceEvent.Href"/> as it
    /// is. Any other is made absolute under the request's base URI, so an event raised outside a request is left with no
    /// href. <see langword="null"/>, which <c>BuildUrl</c> returns when it cannot fill the URL, leaves the event with no
    /// href and logs a warning: the deletion itself has succeeded, and an href made from the command's values instead could
    /// name another resource. An <see cref="ResourceEvent.Href"/> set directly is replaced, as it is on every event.
    /// </para>
    /// </remarks>
    /// <param name="href">The URL of the deleted resource: absolute, or relative to the API's base URI.</param>
    /// <returns>A deleted event with no resource body.</returns>
    public static ResourceDeleted<TResource> ForHref(string? href)
    {
        return new ResourceDeleted<TResource>(new GivenResourceEventHref(href));
    }
}

/// <summary>
/// The URL a resource event with no resource was given for its href. The event holds none at all when it was given none,
/// which is not the same as having been given a <see langword="null"/> one: that one leaves the event with no href.
/// </summary>
/// <param name="Url">The URL, absolute or relative to the API's base URI, or <see langword="null"/> when it could not be made.</param>
internal readonly record struct GivenResourceEventHref(string? Url);
