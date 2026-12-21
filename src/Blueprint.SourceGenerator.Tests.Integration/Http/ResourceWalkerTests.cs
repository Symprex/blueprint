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
