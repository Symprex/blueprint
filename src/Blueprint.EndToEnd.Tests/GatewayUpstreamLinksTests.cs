using System.Net;
using Blueprint.EndToEnd.Tests.SampleSystem;
using Blueprint.Model;
using Blueprint.SourceGenerator.Sample.Api;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// Upstream link gating in code, for a gateway's hand-written handlers (D6): <c>[UpstreamLinks&lt;TInner&gt;]</c> gates a
/// hand-written operation's links as <c>[Expose&lt;TInner&gt;]</c> gates an exposed one's, and
/// <see cref="ApiResource.CopyReadLinksFrom"/> carries the links the inner service wrote on a resource onto the gateway's
/// own resource a handler maps it to.
/// </summary>
[Collection(SampleSystemCollection.Name)]
public sealed class GatewayUpstreamLinksTests(SampleSystemFixture system)
{
    [Fact]
    public async Task A_hand_mapped_templates_archive_link_shows_only_where_the_inner_service_showed_its_own()
    {
        // The inner service's ArchiveTemplateLinkChecker hides its archive link on an archived template. The gateway's
        // hand-written handler maps the template to its own GatewayTemplateResource, and restates no such check.
        var unarchived = this.SeedTemplateInStore("Mapped Unarchived Template");
        var archived = this.SeedTemplateInStore("Mapped Archived Template", isArchived: true);

        // The control: the inner service itself shows its link on the one and hides it on the other.
        GatewayExposeTests.LinksOf(await this.GetInnerJsonAsync($"api/templates/{unarchived}")).Should().ContainKey("archive");
        GatewayExposeTests.LinksOf(await this.GetInnerJsonAsync($"api/templates/{archived}")).Should().NotContainKey("archive");

        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var shown = GatewayExposeTests.LinksOf(await GatewayExposeTests.GetJsonAsync(caller, $"gateway/mapped-templates/{unarchived}"));
        var hidden = GatewayExposeTests.LinksOf(await GatewayExposeTests.GetJsonAsync(caller, $"gateway/mapped-templates/{archived}"));

        shown.Should().ContainKey("archive")
            .WhoseValue.Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/mapped-templates/{unarchived}/archive").ToString());
        hidden.Should().NotContainKey("archive");

        // Only the gated link: the mapped template's self link, to an operation the inner service cannot vouch for, shows.
        hidden.Should().ContainKey("self");
        shown.Values.Concat(hidden.Values).Should().OnlyContain(href => href.StartsWith(system.Gateway.BaseAddress.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_hand_mapped_templates_archive_link_archives_the_template_through_the_inner_service()
    {
        var id = this.SeedTemplateInStore("Mapped Template Archived Through The Gateway");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        var href = GatewayExposeTests.LinksOf(await GatewayExposeTests.GetJsonAsync(caller, $"gateway/mapped-templates/{id}"))["archive"];

        var response = await caller.DeleteAsync(href);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());
        (await inner.GetAsync($"api/templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<string> GetInnerJsonAsync(string path)
    {
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());

        return await GatewayExposeTests.GetJsonAsync(inner, path);
    }

    /// <summary>
    /// Creates a template directly in the inner app's store, archived or not, and returns its id, for the reason
    /// <c>GatewayExposeTests</c> gives for seeding there.
    /// </summary>
    private string SeedTemplateInStore(string name, bool isArchived = false)
    {
        var template = system.Inner.Services.GetRequiredService<TemplateStore>().Create(name, $"<p>{name}</p>", name);
        template.IsArchived = isArchived;

        return template.Id;
    }
}
