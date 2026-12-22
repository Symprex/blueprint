using System.Collections;

namespace Blueprint.Model;

/// <summary>
/// Walks from a root value (a resource, a collection of them, or a resource collection) down through every resource it
/// holds, at any depth, and hands each resource it reaches to an <see cref="IResourceVisitor"/> once.
/// </summary>
/// <remarks>
/// <para>
/// A resource's properties are reached through <see cref="ApiResource.WalkChildren"/>, which the source generator writes
/// for each <c>partial</c> resource as one step of this walk: it hands each property that may be, or hold, a resource to
/// <see cref="WalkProperty"/>. Nothing here reflects over a type, so the walk is safe under trimming and native AOT. The walk
/// is breadth first over a queue and remembers every resource and collection it has queued by reference, so a resource
/// reached twice is visited once and a cycle ends.
/// </para>
/// <para>
/// The root is enumerated whatever sequence it is, so a caller that will enumerate it again (a serializer) materialises a
/// query first. A collection held in a property must be materialised (an <see cref="ICollection"/> or an
/// <see cref="IReadOnlyCollection{T}"/>): a deferred sequence is built again when it is enumerated a second time, so the
/// resources visited would not be the ones written, and its work would run twice. The build rejects a property declared as
/// one (BP015); one reached through a property the compiler cannot see into (<see cref="object"/>, an interface, a type
/// parameter) fails the walk here, unenumerated. A dictionary's values are walked. A collection's items need not be alike:
/// nulls and items that are not resources are passed over, and an item that is itself a materialised collection is walked
/// into. A root that is a deferred sequence is the exception: its enumeration stops at the first item that is not a resource,
/// so a query of other values is not run to its end before the serializer runs it again.
/// </para>
/// </remarks>
public sealed class ResourceWalker
{
    private readonly HashSet<object> _queued = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<Pending> _pending = new();
    private readonly IResourceVisitor _visitor;

    // The resource whose children are being walked, which an error names.
    private ApiResource? _holder;

    private ResourceWalker(IResourceVisitor visitor)
    {
        this._visitor = visitor;
    }

    /// <summary>
    /// Walks from <paramref name="root"/>, handing <paramref name="visitor"/> each resource reached, in the order reached:
    /// the root first, then breadth first through what it holds.
    /// </summary>
    /// <param name="root">The value to walk from, such as a response's content.</param>
    /// <param name="visitor">The visitor to hand each resource to.</param>
    /// <exception cref="InvalidOperationException">A property holds a deferred sequence, whose resources could not be
    /// visited without enumerating it a second time.</exception>
    public static void Walk(object root, IResourceVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(visitor);

        var walker = new ResourceWalker(visitor);

        walker._queued.Add(root);
        walker.Step(new Pending(root, null, null));

        while (walker._pending.TryDequeue(out var next))
        {
            walker.Step(next);
        }
    }

    /// <summary>
    /// Walks from <paramref name="root"/> as <see cref="Walk"/> does and returns each resource reached, in the order
    /// reached, for a caller that acts on them once the walk is complete (the link step, whose linking is asynchronous,
    /// which a visit is not).
    /// </summary>
    /// <param name="root">The value to walk from, such as a response's content.</param>
    /// <returns>The resources reached, each once.</returns>
    /// <exception cref="InvalidOperationException">A property holds a deferred sequence, whose resources could not be
    /// visited without enumerating it a second time.</exception>
    public static IReadOnlyList<ILinkableResource> Collect(object root)
    {
        var collector = new ResourceCollector();

        Walk(root, collector);

        return collector.Resources;
    }

    /// <summary>
    /// Queues the value of one of the current resource's properties to be walked, if it is a resource or a materialised
    /// collection that has not been reached before. Called by a generated <see cref="ApiResource.WalkChildren"/> override.
    /// </summary>
    /// <param name="value">The property's value, which may be <see langword="null"/>.</param>
    /// <param name="property">The property's path from the resource, its names joined with dots (<c>Address.Resident</c>),
    /// which the error names when the value cannot be walked.</param>
    /// <exception cref="InvalidOperationException">The value is a deferred sequence, whose resources could not be visited
    /// without enumerating it a second time.</exception>
    public void WalkProperty(object? value, string property)
    {
        var holder = this._holder?.GetType().Name;

        switch (value)
        {
            case null:
                return;

            // A resource collection's items are held by this property too, so a deferred one among them is named by it.
            case IApiResourceCollection:
                this.Enqueue(value, property, holder);
                return;

            case ILinkableResource:
                this.Enqueue(value, null, null);
                return;

            default:
                this.EnqueueHeld(value, property, holder);
                return;
        }
    }

    /// <summary>
    /// Whether <paramref name="value"/> is a collection whose items are already in memory: an
    /// <see cref="IReadOnlyCollection{T}"/> of a reference type, or a non-generic <see cref="ICollection"/> (an
    /// <c>ArrayList</c>, a <c>Hashtable</c>'s values) other than an array of a value type, which holds no resource.
    /// </summary>
    private static bool IsMaterialisedCollection(object value)
    {
        return value is IReadOnlyCollection<object>
            || (value is ICollection && (value is not Array || value is IEnumerable<object>));
    }

    /// <summary>
    /// The items of a collection queued to be walked: a resource collection's, or a sequence's, each as an object.
    /// </summary>
    private static IEnumerable<object?>? GetItems(object value)
    {
        return value switch
        {
            IApiResourceCollection collection => collection.GetEnumerable(),
            IDictionary dictionary => dictionary.Values.Cast<object?>(),
            IEnumerable<object> sequence => sequence,
            ICollection collection when IsMaterialisedCollection(collection) => collection.Cast<object?>(),
            _ => null,
        };
    }

    /// <summary>
    /// Queues a value held, directly or inside a collection, by <paramref name="property"/> of the resource named
    /// <paramref name="holder"/>: a materialised collection, or a dictionary's values, is queued with that property so a
    /// deferred sequence found inside it can be named, and a deferred sequence fails the walk unenumerated.
    /// </summary>
    private void EnqueueHeld(object value, string property, string? holder)
    {
        if (value is IDictionary)
        {
            // Queued as itself, not as its values (a view that may be made afresh on each read, which would never be
            // recognised as reached), and walked through its values (see GetItems).
            this.Enqueue(value, property, holder);
        }
        else if (IsMaterialisedCollection(value))
        {
            this.Enqueue(value, property, holder);
        }
        else if (value is IEnumerable<object> or IAsyncEnumerable<object>)
        {
            throw new InvalidOperationException(
                $"The '{property}' property of '{holder}' holds a deferred sequence ('{value.GetType().Name}'), "
                + "whose resources cannot be reached without enumerating it a second time. Materialise it before returning the "
                + "resource, for example with .ToList().");
        }
    }

    private void Enqueue(object? value, string? property, string? holder)
    {
        if (value is null)
        {
            return;
        }

        if (this._queued.Add(value))
        {
            this._pending.Enqueue(new Pending(value, property, holder));
        }
    }

    private void Step(Pending pending)
    {
        var value = pending.Value;

        if (value is ILinkableResource linkable)
        {
            this._visitor.Visit(linkable);
        }

        if (value is ApiResource resource)
        {
            this._holder = resource;
            resource.WalkChildren(this);
        }

        // IApiResourceCollection (paged/list) takes priority, otherwise a raw collection.
        var items = GetItems(value);

        if (items is null)
        {
            return;
        }

        // Every collection queued from a property is materialised (WalkProperty rejects any other), so only the root may be
        // a deferred sequence. That one is not read to its end when what it yields is not resources, because the serializer
        // will enumerate it again.
        var deferred = value is not IApiResourceCollection && !IsMaterialisedCollection(value);

        foreach (var item in items)
        {
            switch (item)
            {
                case null:
                    continue;

                // An item may itself be a resource collection (a ListApiResource inside another collection), whose own
                // items are walked in turn.
                case IApiResourceCollection:
                    this.Enqueue(item, pending.Property, pending.Holder);
                    break;

                case ILinkableResource:
                    this.Enqueue(item, null, null);
                    break;

                // Inside a collection a property holds, an item is held by that property, so a deferred one fails the walk
                // as the property itself would.
                case { } held when pending.Property is { } property:
                    this.EnqueueHeld(held, property, pending.Holder);
                    break;

                case IDictionary:
                    this.Enqueue(item, null, null);
                    break;

                case { } innerCollection when IsMaterialisedCollection(innerCollection):
                    this.Enqueue(innerCollection, null, null);
                    break;

                default:
                    if (deferred)
                    {
                        return;
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// A value waiting to be walked.
    /// </summary>
    /// <param name="Value">The value.</param>
    /// <param name="Property">The property that holds it, directly or inside a collection, when it is a collection reached
    /// through one; otherwise <see langword="null"/>.</param>
    /// <param name="Holder">The name of the resource type that property belongs to.</param>
    private readonly record struct Pending(object Value, string? Property, string? Holder);

    /// <summary>
    /// The visitor behind <see cref="Collect"/>: keeps each resource it is handed, in order.
    /// </summary>
    private sealed class ResourceCollector : IResourceVisitor
    {
        public List<ILinkableResource> Resources { get; } = [];

        public void Visit(ILinkableResource resource)
        {
            this.Resources.Add(resource);
        }
    }
}
