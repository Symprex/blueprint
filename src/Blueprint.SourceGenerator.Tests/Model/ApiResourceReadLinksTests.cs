using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Blueprint.Model;

namespace Blueprint.SourceGenerator.Tests.Model;

/// <summary>
/// A resource's <c>$links</c> are read from JSON as any other data is, and only the links this process added are written, so
/// that a service answering with a resource it read from another never sends that service's hrefs (Symprex/blueprint#288).
/// </summary>
/// <remarks>
/// Most run over reflection and over a source-generated context. The context is this assembly's, not
/// <see cref="ApiResource"/>'s, as every consumer's is: an internal property carrying <c>$links</c> would be left out of it.
/// </remarks>
public sealed class ApiResourceReadLinksTests
{
    private const string LinkedJson = """{"$links":{"self":{"href":"http://inner/1","type":"test"},"archive":{"href":"http://inner/1/archive"}},"id":"1"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Links_are_read_with_their_hrefs_and_types(bool generated)
    {
        var resource = Read(LinkedJson, generated);

        resource.Id.Should().Be("1");
        resource.Links.Should().HaveCount(2);
        resource.Links["self"].Should().Be(new Link { Href = "http://inner/1", Type = "test" });
        resource.Links["archive"].Should().Be(new Link { Href = "http://inner/1/archive" });
        resource.HasLink("archive").Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_that_was_read_is_never_written(bool generated)
    {
        WrittenLinks(Read(LinkedJson, generated), generated).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_that_was_added_is_written(bool generated)
    {
        var resource = new ReadLinksTestApiResource { Id = "1" };
        resource.AddLink("self", new Link { Href = "/own/1" });

        WrittenLinks(resource, generated).Should().BeEquivalentTo(new Dictionary<string, string> { ["self"] = "/own/1" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adding_a_link_replaces_the_one_read_under_its_rel_and_only_it_is_written(bool generated)
    {
        var resource = Read(LinkedJson, generated);

        resource.AddLink("self", new Link { Href = "/own/1" });

        resource.Links["self"].Href.Should().Be("/own/1");
        resource.Links["archive"].Href.Should().Be("http://inner/1/archive");
        WrittenLinks(resource, generated).Should().BeEquivalentTo(new Dictionary<string, string> { ["self"] = "/own/1" });
    }

    [Fact]
    public void Adding_the_very_link_that_was_read_passes_it_through()
    {
        // The one way another service's href is written: code that asks for it by name.
        var resource = Read(LinkedJson, generated: false);

        resource.AddLink("archive", resource.Links["archive"]);

        WrittenLinks(resource, generated: false).Should().BeEquivalentTo(new Dictionary<string, string> { ["archive"] = "http://inner/1/archive" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Adding_a_read_link_back_after_it_was_removed_passes_it_through(bool clear)
    {
        // Used to be dropped without a word: only a link still in the dictionary was copied, and this one was not.
        var resource = Read(LinkedJson, generated: false);
        var archive = resource.Links["archive"];

        if (clear)
        {
            resource.Links.Clear();
        }
        else
        {
            resource.Links.Remove("archive");
        }

        resource.AddLink("archive", archive);

        WrittenLinks(resource, generated: false).Should().BeEquivalentTo(new Dictionary<string, string> { ["archive"] = "http://inner/1/archive" });
    }

    [Fact]
    public void A_link_set_on_the_dictionary_itself_is_the_processs_own()
    {
        var resource = Read(LinkedJson, generated: false);

        resource.Links["self"] = new Link { Href = "/own/1" };

        WrittenLinks(resource, generated: false).Should().BeEquivalentTo(new Dictionary<string, string> { ["self"] = "/own/1" });
    }

    [Fact]
    public void A_second_different_link_added_under_a_rel_that_was_read_still_throws()
    {
        var resource = Read(LinkedJson, generated: false);
        resource.AddLink("self", new Link { Href = "/own/1" });

        // Equal to the one already added: nothing to do.
        resource.AddLink("self", new Link { Href = "/own/1" });
        var act = () => resource.AddLink("self", new Link { Href = "/own/2" });

        act.Should().Throw<InvalidOperationException>().WithMessage("*'self'*/own/2*already been added*/own/1*");
    }

    [Fact]
    public void A_link_its_constructor_added_is_kept_over_the_one_read()
    {
        var resource = JsonSerializer.Deserialize<ConstructorLinkedTestApiResource>("""{"$links":{"self":{"href":"http://inner/1"}}}""", Options(generated: false))!;

        resource.Links["self"].Href.Should().Be("/own/constructed");
        WrittenLinks(resource, generated: false).Should().BeEquivalentTo(new Dictionary<string, string> { ["self"] = "/own/constructed" });
    }

    [Theory]
    [InlineData("""{"id":"1"}""")]
    [InlineData("""{"$links":null,"id":"1"}""")]
    [InlineData("""{"$links":{},"id":"1"}""")]
    public void A_resource_read_with_no_links_has_none_and_takes_its_own(string json)
    {
        var resource = Read(json, generated: true);
        resource.Links.Should().BeEmpty();

        resource.AddLink("self", new Link { Href = "/own/1" });

        WrittenLinks(resource, generated: true).Should().BeEquivalentTo(new Dictionary<string, string> { ["self"] = "/own/1" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_nested_resources_links_are_read_and_never_written_either(bool generated)
    {
        var resource = Read("""{"id":"1","child":{"$links":{"self":{"href":"http://inner/2"}},"id":"2"}}""", generated);

        resource.Child!.Links["self"].Href.Should().Be("http://inner/2");
        Write(resource, generated).Should().NotContain("inner");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_resource_held_as_the_interface_writes_its_own_links_and_never_the_read_ones(bool generated)
    {
        // Written by the interface's members, not the resource's, which used to write every link it had.
        var child = Read(LinkedJson, generated);
        child.AddLink("self", new Link { Href = "/own/1" });

        var json = Write(new ReadLinksTestApiResource { Id = "holder", Linkable = child }, generated);

        json.Should().NotContain("inner");
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("linkable").GetProperty("$links").GetProperty("self").GetProperty("href").GetString().Should().Be("/own/1");
    }

    [Fact]
    public void Copied_links_are_readable_on_the_target_and_not_written_by_it()
    {
        var target = new ReadLinksTestApiResource { Id = "mapped" };
        target.AddLink("self", new Link { Href = "/own/mapped" });

        target.CopyReadLinksFrom(Read(LinkedJson, generated: false));

        target.Links["archive"].Href.Should().Be("http://inner/1/archive");
        target.Links["self"].Href.Should().Be("/own/mapped", "a link the target's own host added is not replaced by one that was read");
        WrittenLinks(target, generated: false).Should().BeEquivalentTo(new Dictionary<string, string> { ["self"] = "/own/mapped" });
    }

    [Fact]
    public void Copying_from_a_resource_that_read_none_leaves_the_target_with_no_read_links()
    {
        var target = Read(LinkedJson, generated: false);
        target.AddLink("self", new Link { Href = "/own/1" });

        target.CopyReadLinksFrom(new ReadLinksTestApiResource { Id = "built" });

        target.Links.Should().ContainSingle().Which.Value.Href.Should().Be("/own/1");
    }

    private static ReadLinksTestApiResource Read(string json, bool generated)
    {
        return (ReadLinksTestApiResource)JsonSerializer.Deserialize(json, Options(generated).GetTypeInfo(typeof(ReadLinksTestApiResource)))!;
    }

    private static string Write(ApiResource resource, bool generated)
    {
        return JsonSerializer.Serialize(resource, Options(generated).GetTypeInfo(resource.GetType()));
    }

    private static Dictionary<string, string> WrittenLinks(ApiResource resource, bool generated)
    {
        using var document = JsonDocument.Parse(Write(resource, generated));

        return document.RootElement.GetProperty("$links").EnumerateObject()
            .ToDictionary(static l => l.Name, static l => l.Value.GetProperty("href").GetString()!);
    }

    private static JsonSerializerOptions Options(bool generated)
    {
        return new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = generated ? ReadLinksTestContext.Default : new DefaultJsonTypeInfoResolver(),
        };
    }

    private sealed class ConstructorLinkedTestApiResource : ApiResource
    {
        public ConstructorLinkedTestApiResource()
        {
            this.AddLink("self", new Link { Href = "/own/constructed" });
        }

        /// <inheritdoc/>
        public override string Object => "constructorLinkedTest";
    }
}

internal sealed partial class ReadLinksTestApiResource : ApiResource
{
    /// <inheritdoc/>
    public override string Object => "readLinksTest";

    public string? Id { get; set; }

    public ReadLinksTestApiResource? Child { get; set; }

    public ILinkableResource? Linkable { get; set; }
}

[JsonSerializable(typeof(ReadLinksTestApiResource))]
internal sealed partial class ReadLinksTestContext : JsonSerializerContext;
