using System.Collections;
using Blueprint.Model;

namespace Blueprint.Http;

/// <summary>
/// Finds every resource the link step links: the content, the items of a collection, and every resource reached from
/// those through properties, at any depth, each once.
/// </summary>
/// <remarks>
/// <para>
/// A resource's properties are reached through <see cref="ApiResource.VisitNestedResources"/>, which the source generator
/// writes for each <c>partial</c> resource, so nothing here reflects over a type. The walk is breadth first over a queue and
/// remembers every resource and collection it has queued by reference, so a resource reached twice is linked once and a cycle
/// ends.
/// </para>
/// <para>
/// The content is enumerated as it always was, whatever sequence it is (a query is materialised before the walk). A
/// collection held in a property must be materialised (an <see cref="ICollection"/> or an
/// <see cref="IReadOnlyCollection{T}"/>): a deferred sequence is built again when the serializer enumerates it, so the
/// resources linked would not be the ones written, and its work would run twice. The build rejects a property declared as
/// one (BP015); one reached through a property the compiler cannot see into (<see cref="object"/>, an interface, a type
/// parameter) fails the link step here, unenumerated, rather than be written with no links. As for the content, a
/// collection's items are taken to be alike: the enumeration stops at the first item that is neither a resource nor a
/// resource collection.
/// </para>
/// </remarks>
internal sealed class NestedResourceWalk : INestedResourceVisitor
{
    private readonly HashSet<object> _queued = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<object> _pending = new();

    // The resource whose properties are being visited, which an error names.
    private ApiResource? _holder;

    /// <summary>
    /// Initializes a new instance of the <see cref="NestedResourceWalk"/> class, walking from <paramref name="content"/>.
    /// </summary>
    /// <param name="content">The result's content.</param>
    public NestedResourceWalk(object content)
    {
        this._queued.Add(content);
        this.Walk(content);

        while (this._pending.TryDequeue(out var next))
        {
            this.Walk(next);
        }
    }

    /// <summary>
    /// Gets every resource found, in the order it was reached.
    /// </summary>
    public List<ILinkableResource> Linkable { get; } = [];

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The value is a deferred sequence, whose resources could not be linked
    /// without enumerating it a second time.</exception>
    public void Visit(object? value, string property)
    {
        if (value is null or ILinkableResource or IApiResourceCollection)
        {
            this.Enqueue(value);
            return;
        }

        if (IsMaterialisedCollection(value))
        {
            this.Enqueue(value);
        }
        else if (value is IEnumerable<object> or IAsyncEnumerable<object>)
        {
            throw new InvalidOperationException(
                $"The '{property}' property of '{this._holder?.GetType().Name}' holds a deferred sequence ('{value.GetType().Name}'), "
                + "whose resources cannot be linked without enumerating it a second time. Materialise it before returning the "
                + "resource, for example with .ToList().");
        }
    }

    private static bool IsMaterialisedCollection(object value)
    {
        return value is IEnumerable<object> and (ICollection or IReadOnlyCollection<object>);
    }

    private void Enqueue(object? value)
    {
        if (value is null)
        {
            return;
        }

        if (this._queued.Add(value))
        {
            this._pending.Enqueue(value);
        }
    }

    private void Walk(object value)
    {
        if (value is ILinkableResource linkable)
        {
            this.Linkable.Add(linkable);
        }

        if (value is ApiResource resource)
        {
            this._holder = resource;
            resource.VisitNestedResources(this);
        }

        // IApiResourceCollection (paged/list) takes priority, otherwise a raw collection.
        var items = value is IApiResourceCollection collection
            ? collection.GetEnumerable()
            : value as IEnumerable<object>;

        // Every collection queued from a property is materialised (Visit rejects any other), so only the content may be a
        // deferred sequence, which the link step has already materialised when it is a query.
        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item is not (ILinkableResource or IApiResourceCollection))
            {
                // If the first item is not linkable, assume all items are the same type
                break;
            }

            // An item may itself be a resource collection (a ListApiResource inside another collection), whose own items
            // are linked in turn.
            this.Enqueue(item);
        }
    }
}
