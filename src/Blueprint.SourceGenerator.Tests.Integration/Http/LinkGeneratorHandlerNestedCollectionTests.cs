using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Tests proving <see cref="LinkGeneratorHandler"/> recurses into a resource collection
/// (<see cref="IApiResourceCollection"/>) found nested inside an enumerated item, rather than
/// stopping at the outer enumeration. Reproduces Signature365 commit 286bcab22a.
/// </summary>
public class LinkGeneratorHandlerNestedCollectionTests
{
    [Fact]
    public async Task When_enumerated_item_is_itself_a_resource_collection_then_its_children_are_linked()
    {
        var app = new BlueprintApp();
        var descriptor = new ApiOperationDescriptor(typeof(NestedCollectionOperation), "NestedCollectionOperation", "test");
        var context = new ApiOperationContext(new EmptyServiceProvider(), app, descriptor, CancellationToken.None);

        var children = new[]
        {
            new ChildResource { Id = "child-1" },
            new ChildResource { Id = "child-2" },
        };

        // The top-level content is a plain enumerable whose sole item is itself a resource
        // collection (ListApiResource<ChildResource>) — the shape that regressed.
        var nestedCollection = new ListApiResource<ChildResource>(children);
        var content = new List<ListApiResource<ChildResource>> { nestedCollection };
        var result = new OkResult(content);

        await LinkGeneratorHandler.AddLinksAsync(
            new StubApiLinkGenerator(),
            [new ChildResourceLinkGenerator()],
            context,
            result);

        children[0].Links.Should().ContainKey("self", "children of a collection nested inside an enumerated item should be linked");
        children[0].Links["self"].Href.Should().Be("/children/child-1");
        children[1].Links["self"].Href.Should().Be("/children/child-2");
    }

    public static TheoryData<string> Wrappers => ["ok", "created", "accepted"];

    [Theory]
    [MemberData(nameof(Wrappers))]
    public async Task When_a_wrapper_holds_a_projected_query_then_it_keeps_the_linked_list_rather_than_the_query(string wrapper)
    {
        // The link step materialises a query to link its items. A CreatedResult or AcceptedResult used to keep the query
        // (Symprex/blueprint#265), so the host enumerated it again and wrote fresh, unlinked resources.
        var app = new BlueprintApp();
        var descriptor = new ApiOperationDescriptor(typeof(NestedCollectionOperation), "NestedCollectionOperation", "test");
        var context = new ApiOperationContext(new EmptyServiceProvider(), app, descriptor, CancellationToken.None);
        var projected = new[] { "child-1", "child-2" }.AsQueryable().Select(static id => new ChildResource { Id = id });
        OperationResult result = wrapper switch
        {
            "ok" => new OkResult(projected),
            "created" => new CreatedResult(projected),
            _ => new AcceptedResult(projected),
        };

        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, result);

        var content = result switch
        {
            OkResult ok => ok.Content,
            CreatedResult created => created.Content,
            AcceptedResult accepted => accepted.Content,
            _ => null,
        };
        content.Should().NotBeAssignableTo<IQueryable>(wrapper);
        content.Should().BeAssignableTo<IEnumerable<object>>().Which.Cast<ChildResource>()
            .Select(static child => child.Links["self"].Href).Should().Equal("/children/child-1", "/children/child-2");
    }

    [Fact]
    public async Task When_a_typed_created_result_holds_a_projected_query_then_its_linked_content_is_still_its_declared_type()
    {
        // A list of object, which the materialised query used to be, is no IEnumerable<ChildResource>: the typed Content and
        // Unwrap threw InvalidCastException.
        var context = CreateContext();
        var created = new CreatedResult<IEnumerable<ChildResource>>(Project("child-1", "child-2"));

        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, created);

        created.Content.Should().NotBeAssignableTo<IQueryable>();
        created.Content.Select(static child => child.Links["self"].Href).Should().Equal("/children/child-1", "/children/child-2");
        created.Unwrap<IEnumerable<ChildResource>>().Should().HaveCount(2);
    }

    [Fact]
    public async Task When_a_typed_accepted_result_holds_a_projected_query_then_its_linked_content_is_still_its_declared_type()
    {
        var context = CreateContext();
        var accepted = new AcceptedResult<IEnumerable<ChildResource>>(Project("child-1", "child-2"));

        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, accepted);

        accepted.Content.Should().NotBeAssignableTo<IQueryable>();
        accepted.Content.Select(static child => child.Links["self"].Href).Should().Equal("/children/child-1", "/children/child-2");
        accepted.Unwrap<IEnumerable<ChildResource>>().Should().HaveCount(2);
    }

    [Fact]
    public async Task When_a_result_declares_a_query_then_its_linked_content_is_still_a_query_over_the_linked_items()
    {
        // An array of the element type, which the materialised query is, is no IQueryable<T>: a CreatedResult or
        // AcceptedResult declaring one threw InvalidCastException on its typed Content.
        var context = CreateContext();
        var created = new CreatedResult<IQueryable<ChildResource>>(Project("child-1", "child-2"));
        var accepted = new AcceptedResult<IQueryable<ChildResource>>(Project("child-3"));

        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, created);
        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, accepted);

        created.Content.Select(static child => child.Links["self"].Href).ToList().Should().Equal("/children/child-1", "/children/child-2");
        accepted.Content.Select(static child => child.Links["self"].Href).ToList().Should().Equal("/children/child-3");
    }

    [Fact]
    public async Task When_a_query_of_bytes_is_linked_then_its_content_is_still_written_as_numbers()
    {
        // A byte[] is written as a Base64 string where the query was written as a JSON array of numbers: materialising a
        // query of bytes into one changed the response a CreatedResult or AcceptedResult wrote.
        var created = new CreatedResult<IEnumerable<byte>>(new byte[] { 1, 2 }.AsQueryable());
        var accepted = new AcceptedResult<IEnumerable<byte>>(new byte[] { 3 }.AsQueryable());

        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [], CreateContext(), created);
        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [], CreateContext(), accepted);

        System.Text.Json.JsonSerializer.Serialize<object>(created.Content).Should().Be("[1,2]");
        System.Text.Json.JsonSerializer.Serialize<object>(accepted.Content).Should().Be("[3]");
    }

    [Fact]
    public async Task When_a_query_is_linked_then_it_is_run_as_written()
    {
        // A provider translates only the operators it knows: a Cast<object> added to the query to enumerate it made such a
        // provider refuse the query, and the link step fail.
        var context = CreateContext();
        var created = new CreatedResult<IEnumerable<ChildResource>>(new CastRefusingQuery<ChildResource>(Project("child-1")));
        var accepted = new AcceptedResult<IEnumerable<ChildResource>>(new CastRefusingQuery<ChildResource>(Project("child-2")));

        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, created);
        await LinkGeneratorHandler.AddLinksAsync(new StubApiLinkGenerator(), [new ChildResourceLinkGenerator()], context, accepted);

        created.Content.Select(static child => child.Links["self"].Href).Should().Equal("/children/child-1");
        accepted.Content.Select(static child => child.Links["self"].Href).Should().Equal("/children/child-2");
    }

    private static ApiOperationContext CreateContext()
    {
        var descriptor = new ApiOperationDescriptor(typeof(NestedCollectionOperation), "NestedCollectionOperation", "test");

        return new ApiOperationContext(new EmptyServiceProvider(), new BlueprintApp(), descriptor, CancellationToken.None);
    }

    private static IQueryable<ChildResource> Project(params string[] ids)
    {
        return ids.AsQueryable().Select(static id => new ChildResource { Id = id });
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return null;
        }
    }

    private sealed class ChildResourceLinkGenerator : ResourceLinkGenerator<ChildResource>
    {
        protected override ValueTask AddLinksAsync(IApiLinkGenerator apiLinkGenerator, ApiOperationContext context, ChildResource resource)
        {
            resource.AddLink("self", new Link { Href = $"/children/{resource.Id}" });
            return default;
        }
    }

    private sealed class StubApiLinkGenerator : IApiLinkGenerator
    {
        public Link CreateSelfLink<T>(object idDefinition, object? queryString = null) where T : ApiResource
        {
            return new() { Href = string.Empty };
        }

        public Link CreateSelfLink<T>(string id, object? queryString = null) where T : ApiResource
        {
            return new() { Href = string.Empty };
        }

        public Link CreateSelfLink<T>(int id, object? queryString = null) where T : ApiResource
        {
            return new() { Href = string.Empty };
        }

        public Link CreateSelfLink<T>(Guid id, object? queryString = null) where T : ApiResource
        {
            return new() { Href = string.Empty };
        }

        public string? CreateUrl(ApiOperationLink link, object? result = null)
        {
            return null;
        }

        public string CreateUrlTemplate(ApiOperationLink link)
        {
            return string.Empty;
        }

        public string CreateUrl(object operation)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// A query whose provider, like a database's, refuses an operator it does not translate: here <c>Cast</c>.
    /// </summary>
    private sealed class CastRefusingQuery<T>(IQueryable<T> inner) : IQueryable<T>, IQueryProvider
    {
        public Type ElementType => inner.ElementType;

        public System.Linq.Expressions.Expression Expression => inner.Expression;

        public IQueryProvider Provider => this;

        public IEnumerator<T> GetEnumerator()
        {
            return inner.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return this.GetEnumerator();
        }

        public IQueryable CreateQuery(System.Linq.Expressions.Expression expression)
        {
            throw Refuse(expression);
        }

        public IQueryable<TElement> CreateQuery<TElement>(System.Linq.Expressions.Expression expression)
        {
            throw Refuse(expression);
        }

        public object? Execute(System.Linq.Expressions.Expression expression)
        {
            throw Refuse(expression);
        }

        public TResult Execute<TResult>(System.Linq.Expressions.Expression expression)
        {
            throw Refuse(expression);
        }

        private static NotSupportedException Refuse(System.Linq.Expressions.Expression expression)
        {
            return new("The provider cannot translate " + expression);
        }
    }

    private class ChildResource : ApiResource
    {
        public string Id { get; set; } = string.Empty;

        public override string Object => "child";
    }

    private class NestedCollectionOperation
    {
    }
}
