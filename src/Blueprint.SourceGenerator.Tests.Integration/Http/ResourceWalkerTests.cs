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

    private sealed class RecordingVisitor : IResourceVisitor
    {
        public List<ILinkableResource> Visited { get; } = [];

        public void Visit(ILinkableResource resource)
        {
            this.Visited.Add(resource);
        }
    }
}
