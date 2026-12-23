using AwesomeAssertions;
using Blueprint.Model;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves that <see cref="ResourceWalker"/> hands any <see cref="IResourceVisitor"/> the root and every resource reached
/// from it, through the generated <see cref="ApiResource.WalkChildren"/> overrides of the fixture resources in
/// <see cref="LinkGeneratorHandlerNestedResourceTests"/>, so a visitor other than the link step sees what the link step does.
/// </summary>
public class ResourceWalkerTests
{
    [Fact]
    public void The_visitor_is_handed_the_root_then_each_resource_it_holds_once_in_the_order_reached()
    {
        var customer = new NestedCustomerApiResource { Id = "c1" };
        var product = new NestedProductApiResource { Id = "p1" };
        var line = new NestedLineApiResource { Id = "l1", Product = product };
        var order = new NestedOrderApiResource
        {
            Id = "o1",
            Customer = customer,
            Lines = [line],
            Contacts = new Dictionary<string, NestedCustomerApiResource> { ["billing"] = customer },
        };
        line.Order = order;
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(order, visitor);

        visitor.Visited.Should().Equal(order, customer, line, product);
    }

    [Fact]
    public void Collect_returns_every_resource_reached_once_in_the_order_reached()
    {
        var customer = new NestedCustomerApiResource { Id = "c1" };
        var product = new NestedProductApiResource { Id = "p1" };
        var order = new NestedOrderApiResource { Id = "o1", Customer = customer };
        var list = new List<object> { order, product, customer };

        ResourceWalker.Collect(list).Should().Equal(order, product, customer);
    }

    [Fact]
    public void A_collection_root_is_walked_but_only_its_resources_are_visited()
    {
        var first = new NestedProductApiResource { Id = "p1" };
        var second = new NestedProductApiResource { Id = "p2" };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(new List<NestedProductApiResource> { first, second }, visitor);

        visitor.Visited.Should().Equal(first, second);
    }

    [Fact]
    public void A_collection_is_walked_past_nulls_and_items_that_are_not_resources()
    {
        // Enumeration used to stop at the first item that was not a resource, taking the rest to be alike.
        var first = new NestedProductApiResource { Id = "p1" };
        var second = new NestedProductApiResource { Id = "p2" };
        var holder = new WalkedShapesApiResource { Products = [null, first], Mixed = ["note", second] };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, first, second);
    }

    [Fact]
    public void A_collection_of_collections_is_walked_into()
    {
        var first = new NestedProductApiResource { Id = "p1" };
        var second = new NestedProductApiResource { Id = "p2" };
        var holder = new WalkedShapesApiResource { Groups = [[first], [second]] };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, first, second);
    }

    [Fact]
    public void A_collection_that_is_only_an_ICollection_of_T_is_walked()
    {
        // The build accepts it as materialised, so the walk used to reject it as a deferred sequence.
        var product = new NestedProductApiResource { Id = "p1" };
        var holder = new WalkedShapesApiResource { Bag = new ProductBag { product } };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, product);
    }

    [Fact]
    public void A_dictionary_held_through_object_has_its_values_walked()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var holder = new WalkedShapesApiResource { Anything = new Dictionary<string, NestedProductApiResource> { ["main"] = product } };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, product);
    }

    [Fact]
    public void A_deferred_sequence_inside_a_collection_held_through_object_fails_the_walk_unenumerated()
    {
        // The deferred item used to be passed over, so its resources were written with no links checked.
        var enumerated = false;

        IEnumerable<NestedProductApiResource> Related()
        {
            enumerated = true;
            yield return new NestedProductApiResource { Id = "p1" };
        }

        var holder = new WalkedShapesApiResource { Anything = new List<object> { Related() } };

        var walk = () => ResourceWalker.Walk(holder, new RecordingVisitor());

        walk.Should().Throw<InvalidOperationException>()
            .WithMessage("*'Anything'*'WalkedShapesApiResource'*deferred sequence*");
        enumerated.Should().BeFalse();
    }

    [Fact]
    public void A_plain_class_held_in_a_resource_collection_is_walked_into()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var holders = new ListApiResource<WalkedHolder>([new WalkedHolder { Product = product }]);
        var holder = new WalkedShapesApiResource { Holders = holders };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, holders, product);
    }

    [Fact]
    public void A_plain_class_held_through_an_interface_that_exposes_a_resource_is_walked_into()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var holder = new WalkedShapesApiResource { Shaped = new WalkedHolder { Product = product } };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, product);
    }

    [Fact]
    public void A_deferred_sequence_inside_a_resource_collection_held_through_object_fails_the_walk_unenumerated()
    {
        // The resource collection was queued without the property that held it, so its deferred item was passed over.
        var enumerated = false;

        IEnumerable<NestedProductApiResource> Related()
        {
            enumerated = true;
            yield return new NestedProductApiResource { Id = "p1" };
        }

        var holder = new WalkedShapesApiResource { Anything = new ListApiResource<object>([Related()]) };

        var walk = () => ResourceWalker.Walk(holder, new RecordingVisitor());

        walk.Should().Throw<InvalidOperationException>().WithMessage("*'Anything'*deferred sequence*");
        enumerated.Should().BeFalse();
    }

    [Fact]
    public void A_non_generic_collection_held_through_object_is_walked()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var holder = new WalkedShapesApiResource { Anything = new System.Collections.ArrayList { product } };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, product);
    }

    [Fact]
    public async Task A_dictionary_that_holds_itself_ends_the_walk_Async()
    {
        // The dictionary's values were queued rather than the dictionary, and a view made afresh on each read was a new
        // reference each time, so the walk went round the dictionary without end.
        var product = new NestedProductApiResource { Id = "p1" };
        var dictionary = new FreshValuesDictionary { ["product"] = product };
        dictionary["self"] = dictionary;
        var holder = new WalkedShapesApiResource { Anything = dictionary };
        var visitor = new RecordingVisitor();

        var walk = Task.Run(() => ResourceWalker.Walk(holder, visitor));

        (await Task.WhenAny(walk, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(walk, "the walk ends");
        visitor.Visited.Should().BeEquivalentTo(new ILinkableResource[] { holder, product });
    }

    [Fact]
    public void Plain_classes_in_resource_collections_nested_in_collections_are_walked_into()
    {
        // The step into a resource collection's plain classes was planned for a property's own resource collection only,
        // so one inside a list, or inside another resource collection, left them unwalked.
        var first = new NestedProductApiResource { Id = "p1" };
        var second = new NestedProductApiResource { Id = "p2" };
        var inList = new ListApiResource<WalkedHolder>([new WalkedHolder { Product = first }]);
        var inCollection = new ListApiResource<WalkedHolder>([new WalkedHolder { Product = second }]);
        var outer = new ListApiResource<ListApiResource<WalkedHolder>>([inCollection]);
        var holder = new WalkedShapesApiResource { NestedHolders = [inList], NestedResourceHolders = outer };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Contain([first, second]);
    }

    [Fact]
    public void Non_generic_collections_declared_as_such_are_walked()
    {
        var first = new NestedProductApiResource { Id = "p1" };
        var second = new NestedProductApiResource { Id = "p2" };
        var holder = new WalkedShapesApiResource
        {
            Legacy = new System.Collections.ArrayList { first },
            LegacyMap = new System.Collections.Hashtable { ["second"] = second },
        };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, first, second);
    }

    [Fact]
    public void A_partial_resource_collection_of_plain_classes_returned_as_the_root_has_each_item_walked_into()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var holders = new WalkedHolderList([new WalkedHolder { Product = product }]);
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holders, visitor);

        visitor.Visited.Should().Equal(holders, product);
    }

    [Fact]
    public void Plain_classes_held_through_an_interface_in_a_collection_are_walked_into()
    {
        var first = new NestedProductApiResource { Id = "p1" };
        var second = new NestedProductApiResource { Id = "p2" };
        var holder = new WalkedShapesApiResource
        {
            ShapedList = [new WalkedHolder { Product = first }],
            ShapedResources = new ListApiResource<IWalkedHolder>([new WalkedHolder { Product = second }]),
        };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, first, holder.ShapedResources, second);
    }

    [Fact]
    public void A_non_public_property_the_serializer_includes_is_walked()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var holder = new WalkedShapesApiResource { Hidden = product };
        var visitor = new RecordingVisitor();

        ResourceWalker.Walk(holder, visitor);

        visitor.Visited.Should().Equal(holder, product);
    }

    private sealed class RecordingVisitor : IResourceVisitor
    {
        public List<ILinkableResource> Visited { get; } = [];

        public void Visit(ILinkableResource resource)
        {
            this.Visited.Add(resource);
        }
    }
}

/// <summary>
/// A resource holding resources in the less usual shapes <see cref="ResourceWalkerTests"/> proves are walked.
/// </summary>
public partial class WalkedShapesApiResource : ApiResource
{
    /// <summary>Gets or sets products, some of which may be missing.</summary>
    public List<NestedProductApiResource?> Products { get; set; } = [];

    /// <summary>Gets or sets values of any kind, resources among them.</summary>
    public List<object> Mixed { get; set; } = [];

    /// <summary>Gets or sets groups of products.</summary>
    public List<List<NestedProductApiResource>> Groups { get; set; } = [];

    /// <summary>Gets or sets a collection that implements only <see cref="ICollection{T}"/>.</summary>
    public ProductBag? Bag { get; set; }

    /// <summary>Gets or sets a value the compiler cannot see into.</summary>
    public object? Anything { get; set; }

    /// <summary>Gets or sets a resource collection of plain classes that hold resources.</summary>
    public ListApiResource<WalkedHolder>? Holders { get; set; }

    /// <summary>Gets or sets a value seen only through an interface that exposes a resource.</summary>
    public IWalkedHolder? Shaped { get; set; }

    /// <summary>Gets or sets values seen only through an interface that exposes a resource.</summary>
    public List<IWalkedHolder> ShapedList { get; set; } = [];

    /// <summary>Gets or sets a resource collection of values seen only through such an interface.</summary>
    public ListApiResource<IWalkedHolder>? ShapedResources { get; set; }

    /// <summary>Gets or sets resource collections of plain classes, in a list.</summary>
    public List<ListApiResource<WalkedHolder>> NestedHolders { get; set; } = [];

    /// <summary>Gets or sets resource collections of plain classes, in a resource collection.</summary>
    public ListApiResource<ListApiResource<WalkedHolder>>? NestedResourceHolders { get; set; }

    /// <summary>Gets or sets a non-generic list.</summary>
    public System.Collections.ArrayList? Legacy { get; set; }

    /// <summary>Gets or sets a non-generic dictionary.</summary>
    public System.Collections.Hashtable? LegacyMap { get; set; }

    /// <summary>Gets or sets a resource the serializer writes although the property is not public.</summary>
    [System.Text.Json.Serialization.JsonInclude]
    internal NestedProductApiResource? Hidden { get; set; }
}

/// <summary>
/// A dictionary whose <see cref="Values"/> is a new view each time it is read.
/// </summary>
public sealed class FreshValuesDictionary : System.Collections.Hashtable
{
    /// <inheritdoc />
    public override System.Collections.ICollection Values => new System.Collections.ArrayList(base.Values);
}

/// <summary>
/// A resource collection of plain classes that hold resources, returned as a response's root.
/// </summary>
public partial class WalkedHolderList : ListApiResource<WalkedHolder>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="WalkedHolderList"/> class.
    /// </summary>
    /// <param name="values">The holders.</param>
    public WalkedHolderList(IEnumerable<WalkedHolder> values)
        : base(values)
    {
    }
}

/// <summary>
/// An interface that exposes a resource, which a plain class implements.
/// </summary>
public interface IWalkedHolder
{
    /// <summary>Gets the product held.</summary>
    NestedProductApiResource? Product { get; }
}

/// <summary>
/// A plain class, not a resource, that holds one.
/// </summary>
public sealed class WalkedHolder : IWalkedHolder
{
    /// <inheritdoc />
    public NestedProductApiResource? Product { get; set; }
}

/// <summary>
/// A materialised collection that is neither a non-generic <see cref="System.Collections.ICollection"/> nor an
/// <see cref="IReadOnlyCollection{T}"/>.
/// </summary>
public sealed class ProductBag : ICollection<NestedProductApiResource>
{
    private readonly List<NestedProductApiResource> _items = [];

    /// <inheritdoc />
    public int Count => this._items.Count;

    /// <inheritdoc />
    public bool IsReadOnly => false;

    /// <inheritdoc />
    public void Add(NestedProductApiResource item)
    {
        this._items.Add(item);
    }

    /// <inheritdoc />
    public void Clear()
    {
        this._items.Clear();
    }

    /// <inheritdoc />
    public bool Contains(NestedProductApiResource item)
    {
        return this._items.Contains(item);
    }

    /// <inheritdoc />
    public void CopyTo(NestedProductApiResource[] array, int arrayIndex)
    {
        this._items.CopyTo(array, arrayIndex);
    }

    /// <inheritdoc />
    public bool Remove(NestedProductApiResource item)
    {
        return this._items.Remove(item);
    }

    /// <inheritdoc />
    public IEnumerator<NestedProductApiResource> GetEnumerator()
    {
        return this._items.GetEnumerator();
    }

    /// <inheritdoc />
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
    {
        return this.GetEnumerator();
    }
}
