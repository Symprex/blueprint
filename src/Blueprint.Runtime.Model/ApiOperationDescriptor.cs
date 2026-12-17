using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Blueprint.Model;

/// <summary>
/// A descriptor of an operation, containing details such as the URL from
/// which the operation can be executed, and the type that represents the actual operation.
/// </summary>
public class ApiOperationDescriptor
{
    private readonly FrozenDictionary<string, IReadOnlyList<Attribute>> _propertyAttributes;

    private readonly List<ApiOperationUrl> _urls = new();
    private readonly List<ApiOperationLink> _links = new();

    private readonly Dictionary<Type, object> _featureData = new();
    private FrozenDictionary<Type, object>? _frozenFeatureData;

    // private readonly List<ResponseDescriptor> _responses = new();
    // private readonly List<IOperationExecutorBuilder> _handlers = new();

    /// <summary>
    /// Initialises a new instance of the <see cref="ApiOperationDescriptor" /> class.
    /// </summary>
    /// <param name="operationType">The type of the operation.</param>
    /// <param name="name">The name of the operation. Typically this is the class name of the operation with <c>Query</c> and <c>Command</c> removed.</param>
    /// <param name="source">The source of this operation descriptor. Useful for determining _how_ an operation
    /// has found (i.e. scan vs explicit).</param>
    public ApiOperationDescriptor(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties)] Type operationType,
        string name,
        string source)
    {
        this.OperationType = operationType;
        this.Source = source;
        this._propertyAttributes = CreatePropertyAttributes(operationType);
        this.TypeAttributes = System.Attribute.GetCustomAttributes(operationType);

        this.Name = name;
    }

    /// <summary>
    /// Gets or sets the name of the operation, which is the class name of the operation with Query and Command removed.
    /// </summary>
    public string Name { get; set; }

    /// <summary>
    /// Gets the type that represents this operation, a type that defines the parameters required (or
    /// optional parameters), plus any other metadata that is used by middleware components to
    /// decide what action to take (for example any declarative permissions in the form of
    /// attributes).
    /// </summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties)]
    public Type OperationType { get; }

    /// <summary>
    /// The source of this operation descriptor. Useful for determining _how_ an operation
    /// has found (i.e. scan vs explicit).
    /// </summary>
    public string Source { get; }

    /// <summary>
    /// Gets the custom attributes declared on the operation type. Consumers can use this to inspect
    /// declarative metadata (e.g., custom authorization attributes, feature flags) at runtime without
    /// needing to call reflection APIs directly.
    /// </summary>
    public IReadOnlyList<Attribute> TypeAttributes { get; }

    /// <summary>
    /// Gets all registered <see cref="ApiOperationLink" />s for this descriptor.
    /// </summary>
    public IReadOnlyList<ApiOperationLink> Links => this._links;

    /// <summary>
    /// Gets all registered <see cref="ApiOperationUrl" />s for this descriptor.
    /// </summary>
    public IReadOnlyList<ApiOperationUrl> Urls => this._urls;

    /// <summary>
    /// Gets or sets a value indicating whether this operation is exposed via HTTP endpoints.
    /// Operations without registered URLs are not exposed. This property can also be set to
    /// <see langword="false"/> explicitly to hide an operation from link generation and OpenAPI
    /// documentation while keeping it available for internal dispatch.
    /// </summary>
    public bool IsExposed { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether this operation allows anonymous (unauthenticated) access.
    /// Set to <see langword="true"/> by the generated descriptor when <c>[AllowAnonymous]</c> is present
    /// on the operation type. Consumers can read this at runtime for auth manifest generation or
    /// link visibility decisions.
    /// </summary>
    public bool AnonymousAccessAllowed { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this operation needs an <c>IIdempotencyStore</c>. Set to <see langword="true"/>
    /// by the generated descriptor when the operation declares a <c>Blueprint.Idempotency.IdempotencyKeyAttribute</c>
    /// property it stores, whose pipeline then answers a repeated request from the store, so that the host can find, without
    /// reflection, the operations that cannot run until a store is registered.
    /// </summary>
    /// <remarks>
    /// An <c>[Expose]</c> forwarder that carries an inner operation's key property, or a key marked <c>Forwarded</c>, is not
    /// set: it forwards the key to the operation that stores it, and needs no store of its own.
    /// </remarks>
    public bool IdempotencyStoreRequired { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a request to this operation must send its idempotency key. By default the key
    /// is optional: a request without one runs as it would without the store. Set to <see langword="true"/> by the generated
    /// descriptor for a key marked <c>[IdempotencyKey(Required = true)]</c>, or by <c>RequireIdempotencyKeys()</c> for every
    /// operation of an app; a request without a key is then answered with a 400, and the OpenAPI document marks the header
    /// required. It has no effect on an operation without an idempotency key.
    /// </summary>
    public bool IdempotencyKeyForced { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this operation can take the app-wide idempotency key <c>UseIdempotencyKeys()</c>
    /// turns on (#242). Set to <see langword="true"/> by the generated descriptor for a command that would be accepted with an
    /// <c>Blueprint.Idempotency.IdempotencyKeyAttribute</c> property and declares none: one that saves and can be rerun, is
    /// not anonymous, and has a result a record can hold and a replay rebuild.
    /// </summary>
    public bool AppWideIdempotencyKeyEligible { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this operation answers a repeated request from the idempotency store by the
    /// key the request sends, with no key property (#242). Set to <see langword="true"/> by <c>UseIdempotencyKeys()</c> on
    /// every operation of its app that is <see cref="AppWideIdempotencyKeyEligible"/>, which also sets
    /// <see cref="IdempotencyStoreRequired"/>. The key is the context's <c>IdempotencyKey</c>, else the request's
    /// <c>Idempotency-Key</c> header.
    /// </summary>
    public bool AppWideIdempotencyKey { get; set; }

    /// <summary>
    /// Gets or sets an optional compiled factory that creates new instances of the operation type without
    /// <see cref="Activator.CreateInstance(Type)"/> reflection. Source-generated descriptor code sets this
    /// to a <c>static () =&gt; new TOperation()</c> lambda so the per-request allocation avoids the
    /// activator overhead entirely.
    /// </summary>
    public Func<object>? InstanceFactory { get; set; }

    /// <summary>
    /// Adds a link for this descriptor.
    /// </summary>
    /// <param name="apiOperationUrl">The URL to add.</param>
    /// <exception cref="NotImplementedException">If the link has not been created for this descriptor.</exception>
    public void AddUrl(ApiOperationUrl apiOperationUrl)
    {
        foreach (var u in this._urls)
        {
            if (u.UrlFormat == apiOperationUrl.UrlFormat)
            {
                throw new InvalidOperationException(
                    $"Cannot add a URL with the same URL format as an existing URL. Tried to add {apiOperationUrl.UrlFormat}");
            }
        }

        this._urls.Add(apiOperationUrl);
    }

    /// <summary>
    /// Adds a link for this descriptor.
    /// </summary>
    /// <param name="link">The link to add.</param>
    /// <exception cref="NotImplementedException">If the link has not been created for this descriptor.</exception>
    public void AddLink(ApiOperationLink link)
    {
        if (link.OperationDescriptor != this)
        {
            throw new InvalidOperationException($"The ApiOperationLink MUST have been created for this ApiOperationDescriptor, but was instead created for the description {link.OperationDescriptor}");
        }

        List<ApiOperationLink>? conflicts = null;

        foreach (var l in this._links)
        {
            if (l.UrlFormat.Equals(link.UrlFormat, StringComparison.CurrentCultureIgnoreCase) &&
                l.OperationDescriptor.Name == link.OperationDescriptor.Name &&
                l.ResourceType == link.ResourceType)
            {
                conflicts ??= new List<ApiOperationLink>(1);
                conflicts.Add(l);
            }
        }

        if (conflicts is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Could not register {link} from {link.OperationDescriptor.Source} as it conflicts with existing Link registrations:\n\n" +
                string.Join("\n", conflicts.Select(static e => $" {e} sourced from {e.OperationDescriptor.Source}")));
        }

        this._links.Add(link);
    }

    /// <summary>
    /// Gets the feature data of the specified type, which provides a pluggable mechanism to add additional
    /// structured data to <see cref="ApiOperationDescriptor" />s, such as HTTP-related data.
    /// </summary>
    /// <typeparam name="TFeatureData">The feature data type to load.</typeparam>
    /// <returns>The feature data of the specified type.</returns>
    /// <exception cref="InvalidOperationException">If no such feature data exists.</exception>
    public TFeatureData? GetFeatureData<TFeatureData>()
    {
        return this.TryGetFeatureData<TFeatureData>(out var featureData) == false
            ? throw new InvalidOperationException($"Could not find feature data of type {typeof(TFeatureData).FullName} for {this.OperationType}")
            : featureData;
    }

    /// <summary>
    /// Tries to get the feature data of the specified type, which provides a pluggable mechanism to add additional
    /// structured data to <see cref="ApiOperationDescriptor" />s, such as HTTP-related data.
    /// </summary>
    /// <param name="feature">The feature data of the specified type.</param>
    /// <typeparam name="TFeatureData">The feature data type to load.</typeparam>
    /// <returns>Whether the feature data exists.</returns>
    public bool TryGetFeatureData<TFeatureData>([NotNullWhen(true)] out TFeatureData? feature)
    {
        var lookup = this._frozenFeatureData is not null
            ? (IReadOnlyDictionary<Type, object>)this._frozenFeatureData
            : this._featureData;

        if (lookup.TryGetValue(typeof(TFeatureData), out var data))
        {
            feature = (TFeatureData)data;

            return true;
        }

        feature = default;
        return false;
    }

    /// <summary>
    /// Adds the given feature data to this descriptor.
    /// </summary>
    /// <typeparam name="TFeatureData">The feature data type being stored for later runtime lookup.</typeparam>
    /// <param name="newFeatureData">The feature data to store.</param>
    public void SetFeatureData<TFeatureData>(TFeatureData newFeatureData) where TFeatureData : class
    {
        this._featureData[typeof(TFeatureData)] = newFeatureData;
    }

    /// <summary>
    /// Freezes internal mutable dictionaries into read-optimized frozen collections.
    /// Called by <see cref="BlueprintApp.Freeze"/> after all registration is complete.
    /// </summary>
    internal void FreezeFeatureData()
    {
        this._frozenFeatureData = this._featureData.ToFrozenDictionary();
    }

    /// <summary>
    /// Gets all declared attributes for the requested public property.
    /// </summary>
    /// <param name="propertyName">The property name.</param>
    /// <returns>The property attributes.</returns>
    public IReadOnlyList<Attribute> GetPropertyAttributes(string propertyName)
    {
        if (this._propertyAttributes.TryGetValue(propertyName, out var propertyAttributes))
        {
            return propertyAttributes;
        }

        throw new InvalidOperationException($"Could not find property '{propertyName}' on operation type {this.OperationType}.");
    }

    private static FrozenDictionary<string, IReadOnlyList<Attribute>> CreatePropertyAttributes(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type operationType)
    {
        return MostDerivedProperties.GetAll(operationType)
            .ToFrozenDictionary(
                static property => property.Name,
                static property => (IReadOnlyList<Attribute>)Attribute.GetCustomAttributes(property, inherit: true),
                StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return this.Name;
    }

    /// <summary>
    /// Creates a new instance of the operation type this descriptor describes.
    /// </summary>
    /// <returns>A new instance of this operation.</returns>
    /// <exception cref="InvalidOperationException">If the operation type does not have a public parameterless constructor.</exception>
    public object CreateInstance()
    {
        if (this.InstanceFactory is { } factory)
        {
            return factory();
        }

        var instance = Activator.CreateInstance(this.OperationType);

        return instance is null ? throw new InvalidOperationException($"Could not create instance of type {this.OperationType}") : instance;
    }
}
