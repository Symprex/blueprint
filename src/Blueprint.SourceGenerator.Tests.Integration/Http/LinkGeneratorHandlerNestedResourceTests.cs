using System.Text.Json.Serialization;
using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves that <see cref="LinkGeneratorHandler"/> links a resource reached through another resource's properties as it
/// links the response content, through the <see cref="ApiResource.VisitNestedResources"/> override the generator writes
/// for each fixture resource below.
/// </summary>
/// <remarks>
/// The handler used to link the content and the items of a collection only, so a resource held in a property was written
/// with <c>"$links": {}</c> and no link check ever ran for it, while the OpenAPI document advertised its links.
/// </remarks>
public class LinkGeneratorHandlerNestedResourceTests
{
    [Fact]
    public async Task A_resource_held_in_a_property_of_the_content_is_linked()
    {
        var order = new NestedOrderApiResource { Id = "o1", Customer = new NestedCustomerApiResource { Id = "c1" } };
        var linker = new RecordingLinkGenerator();

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [linker], CreateContext(), new OkResult(order));

        order.Links["self"].Href.Should().Be("/orders/o1");
        order.Customer.Links["self"].Href.Should().Be("/customers/c1");
    }

    [Fact]
    public async Task Each_resource_in_a_collection_held_in_a_property_is_linked()
    {
        var order = new NestedOrderApiResource
        {
            Id = "o1",
            Lines = [new NestedLineApiResource { Id = "l1" }, new NestedLineApiResource { Id = "l2" }],
            Contacts = new Dictionary<string, NestedCustomerApiResource> { ["billing"] = new() { Id = "c2" } },
            Attachments = [new NestedProductApiResource { Id = "p9" }],
        };

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order));

        order.Lines.Select(static l => l.Links["self"].Href).Should().Equal("/lines/l1", "/lines/l2");
        order.Contacts["billing"].Links["self"].Href.Should().Be("/customers/c2", "a dictionary's values are linked");
        order.Attachments[0].Links["self"].Href.Should().Be("/products/p9", "an array's items are linked");
    }

    [Fact]
    public async Task A_resource_nested_two_deep_is_linked()
    {
        var product = new NestedProductApiResource { Id = "p1" };
        var order = new NestedOrderApiResource { Id = "o1", Lines = [new NestedLineApiResource { Id = "l1", Product = product }] };

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order));

        product.Links["self"].Href.Should().Be("/products/p1");
    }

    [Fact]
    public async Task A_resource_held_by_a_plain_class_or_an_expandable_in_a_property_is_linked()
    {
        var resident = new NestedCustomerApiResource { Id = "c3" };
        var referrer = new NestedCustomerApiResource { Id = "c4" };
        var order = new NestedOrderApiResource
        {
            Id = "o1",
            Address = new NestedAddress { Resident = resident },
            Referrer = new Expandable<NestedCustomerApiResource>("c4") { Value = referrer },
        };

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order));

        resident.Links["self"].Href.Should().Be("/customers/c3");
        referrer.Links["self"].Href.Should().Be("/customers/c4", "an expanded resource is linked like any other");
    }

    [Fact]
    public async Task A_resource_reached_twice_is_linked_once()
    {
        var shared = new NestedCustomerApiResource { Id = "c1" };
        var order = new NestedOrderApiResource
        {
            Id = "o1",
            Customer = shared,
            Contacts = new Dictionary<string, NestedCustomerApiResource> { ["billing"] = shared, ["shipping"] = shared },
        };
        var linker = new RecordingLinkGenerator();

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [linker], CreateContext(), new OkResult(new[] { order, order }));

        linker.Linked.Should().HaveCount(2).And.OnlyHaveUniqueItems("the order and the customer are each linked once");
        linker.Linked.Should().Contain(shared).And.Contain(order);
    }

    [Fact]
    public async Task A_cycle_of_resources_is_linked_once_each_and_ends()
    {
        var order = new NestedOrderApiResource { Id = "o1" };
        var line = new NestedLineApiResource { Id = "l1", Order = order };
        order.Lines = [line];
        order.Parent = order;
        var linker = new RecordingLinkGenerator();

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [linker], CreateContext(), new OkResult(order));

        linker.Linked.Should().HaveCount(2).And.Contain(order).And.Contain(line);
    }

    [Fact]
    public async Task A_property_the_serializer_never_writes_is_not_visited()
    {
        var hidden = new NestedCustomerApiResource { Id = "c5" };
        var order = new NestedOrderApiResource { Id = "o1", Internal = hidden };

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order));

        hidden.Links.Should().BeEmpty("a [JsonIgnore] property is never written, so there are no links of it to show");
    }

    [Fact]
    public async Task A_deferred_sequence_held_in_a_property_typed_object_fails_the_link_step_unenumerated()
    {
        // The compiler cannot see a sequence through object. Linking one that is built again each time it is enumerated
        // would link resources the serializer never writes, and skipping it used to write its resources with no links.
        var enumerations = 0;
        var order = new NestedOrderApiResource { Id = "o1", Extra = Related() };

        var link = () => LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order)).AsTask();

        (await link.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*'Extra'*'NestedOrderApiResource'*.ToList()*");
        enumerations.Should().Be(0);

        IEnumerable<NestedProductApiResource> Related()
        {
            enumerations++;
            yield return new NestedProductApiResource { Id = "p2" };
        }
    }

    [Fact]
    public async Task A_deferred_sequence_held_through_a_plain_class_names_the_path_to_it()
    {
        var order = new NestedOrderApiResource { Id = "o1", Address = new NestedAddress { Note = Enumerable.Range(0, 1).Select(static i => new NestedProductApiResource { Id = $"p{i}" }) } };

        var link = () => LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order)).AsTask();

        (await link.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*'Address.Note'*'NestedOrderApiResource'*");
    }

    [Fact]
    public async Task A_materialised_collection_held_in_a_property_typed_object_is_linked()
    {
        var product = new NestedProductApiResource { Id = "p3" };
        var order = new NestedOrderApiResource { Id = "o1", Extra = new List<NestedProductApiResource> { product } };

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), new OkResult(order));

        product.Links["self"].Href.Should().Be("/products/p3");
    }

    public static TheoryData<string> Results => ["ok", "created", "accepted", "resource-event-result", "resource-event", "collection"];

    [Theory]
    [MemberData(nameof(Results))]
    public async Task Every_result_the_content_of_is_linked_has_its_nested_resources_linked(string kind)
    {
        var customer = new NestedCustomerApiResource { Id = "c1" };
        var order = new NestedOrderApiResource { Id = "o1", Customer = customer };
        OperationResult result = kind switch
        {
            "ok" => new OkResult(order),
            "created" => new CreatedResult(order),
            "accepted" => new AcceptedResult(order),
            "resource-event-result" => new ResourceEventResult(ChangeType.Updated, "order.updated", "o1", order),
            "resource-event" => new ResourceCreated<NestedOrderApiResource>(order),
            _ => new OkResult(new ListApiResource<NestedOrderApiResource>([order])),
        };

        await LinkGeneratorHandler.AddLinksAsync(new NullApiLinkGenerator(), [new RecordingLinkGenerator()], CreateContext(), result);

        customer.Links.Should().ContainKey("self", kind);
    }

    private static ApiOperationContext CreateContext()
    {
        var descriptor = new ApiOperationDescriptor(typeof(NestedResourceOperation), "NestedResourceOperation", "test");

        return new ApiOperationContext(new EmptyServiceProvider(), new BlueprintApp(), descriptor, CancellationToken.None);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return null;
        }
    }

    /// <summary>Adds a <c>self</c> link to every fixture resource and records each one it is given.</summary>
    private sealed class RecordingLinkGenerator : IResourceLinkGenerator
    {
        public List<ILinkableResource> Linked { get; } = [];

        public ValueTask AddLinksAsync(IApiLinkGenerator apiLinkGenerator, ApiOperationContext context, ILinkableResource linkableResource)
        {
            this.Linked.Add(linkableResource);

            var href = linkableResource switch
            {
                NestedOrderApiResource o => $"/orders/{o.Id}",
                NestedLineApiResource l => $"/lines/{l.Id}",
                NestedProductApiResource p => $"/products/{p.Id}",
                NestedCustomerApiResource c => $"/customers/{c.Id}",
                _ => null,
            };

            if (href is not null)
            {
                linkableResource.AddLink("self", new Link { Href = href });
            }

            return default;
        }
    }

    private sealed class NullApiLinkGenerator : IApiLinkGenerator
    {
        public Link CreateSelfLink<T>(object idDefinition, object? queryString = null) where T : ApiResource
        {
            throw new NotSupportedException();
        }

        public Link CreateSelfLink<T>(string id, object? queryString = null) where T : ApiResource
        {
            throw new NotSupportedException();
        }

        public Link CreateSelfLink<T>(int id, object? queryString = null) where T : ApiResource
        {
            throw new NotSupportedException();
        }

        public Link CreateSelfLink<T>(Guid id, object? queryString = null) where T : ApiResource
        {
            throw new NotSupportedException();
        }

        public string? CreateUrl(ApiOperationLink link, object? result = null)
        {
            throw new NotSupportedException();
        }

        public string CreateUrlTemplate(ApiOperationLink link)
        {
            throw new NotSupportedException();
        }

        public string CreateUrl(object operation)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class NestedResourceOperation;
}

/// <summary>An order holding resources every way a resource can hold one.</summary>
public partial class NestedOrderApiResource : ApiResource
{
    public string Id { get; set; } = string.Empty;

    public NestedCustomerApiResource? Customer { get; set; }

    public List<NestedLineApiResource> Lines { get; set; } = [];

    public Dictionary<string, NestedCustomerApiResource>? Contacts { get; set; }

    public NestedProductApiResource[] Attachments { get; set; } = [];

    public NestedAddress? Address { get; set; }

    public Expandable<NestedCustomerApiResource>? Referrer { get; set; }

    public NestedOrderApiResource? Parent { get; set; }

    public object? Extra { get; set; }

    [JsonIgnore]
    public NestedCustomerApiResource? Internal { get; set; }
}

/// <summary>A line of a <see cref="NestedOrderApiResource"/>, which points back at its order.</summary>
public partial class NestedLineApiResource : ApiResource
{
    public string Id { get; set; } = string.Empty;

    public NestedProductApiResource? Product { get; set; }

    public NestedOrderApiResource? Order { get; set; }
}

/// <summary>A product a <see cref="NestedLineApiResource"/> is for.</summary>
public partial class NestedProductApiResource : ApiResource
{
    public string Id { get; set; } = string.Empty;
}

/// <summary>A customer of a <see cref="NestedOrderApiResource"/>.</summary>
public partial class NestedCustomerApiResource : ApiResource
{
    public string Id { get; set; } = string.Empty;
}

/// <summary>A plain class, not a resource, that holds one.</summary>
public sealed class NestedAddress
{
    public NestedCustomerApiResource? Resident { get; set; }

    public string Street { get; set; } = string.Empty;

    public object? Note { get; set; }
}
