using System.Net;
using System.Text.Json;
using Blueprint.EndToEnd.Tests.SampleSystem;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// A resource reached through another resource's properties is linked, on real Kestrel, as one returned on its own is: the
/// sample's <c>GET template-list</c> returns a <c>TemplateListApiResource</c> whose templates are held in its
/// <c>Templates</c> property.
/// </summary>
/// <remarks>
/// The host used to link the content and a collection's items only, so each of these templates was written with
/// <c>"$links": {}</c> and no link check ever ran for it, while the OpenAPI document advertised its <c>x-links</c>.
/// </remarks>
[Collection(SampleSystemCollection.Name)]
public sealed class NestedResourceLinkTests(SampleSystemFixture system)
{
    [Fact]
    public async Task A_template_held_in_a_list_resources_property_is_written_with_its_links()
    {
        var id = await system.SeedTemplateAsync("Nested Linked Template");
        using var caller = system.Inner.CreateClient(system.CreateCallerToken());

        var template = await this.GetNestedTemplateAsync(caller, id);

        var links = template.GetProperty("$links");
        links.GetProperty("self").GetProperty("href").GetString()
            .Should().Be(new Uri(system.Inner.BaseAddress, $"api/templates/{id}").ToString());
        links.TryGetProperty("archive", out _).Should().BeTrue("a caller with template:write may archive it; the links were {0}", links.GetRawText());
    }

    [Fact]
    public async Task A_link_the_caller_may_not_follow_stays_hidden_on_a_nested_template()
    {
        // Archiving needs template:write; a nested template's links are checked for the caller as a top-level one's are.
        var id = await system.SeedTemplateAsync("Nested Read-Only Template");
        using var caller = system.Inner.CreateClient(system.CreateCallerToken("template:read"));

        var template = await this.GetNestedTemplateAsync(caller, id);

        var links = template.GetProperty("$links");
        links.TryGetProperty("self", out _).Should().BeTrue(links.GetRawText());
        links.TryGetProperty("archive", out _).Should().BeFalse("a read-only caller may not archive; the links were {0}", links.GetRawText());
    }

    private async Task<JsonElement> GetNestedTemplateAsync(System.Net.Http.HttpClient caller, string id)
    {
        var response = await caller.GetAsync("api/template-list");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        var body = JsonDocument.Parse(text).RootElement;

        return body.GetProperty("templates").EnumerateArray().Single(t => t.GetProperty("id").GetString() == id);
    }
}
