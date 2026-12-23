using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.HttpClient;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Expansion;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Runs generated gateway pipelines over an upstream whose answer each test writes: a gated link follows the rels of the
/// <c>$links</c> each resource arrived with, whatever kind of result holds it, and no href the upstream wrote leaves the
/// gateway unless its handler adds that link.
/// </summary>
public sealed class GatewayLinkGatingWireTests
{
    private const string Upstream = "http://upstream.internal/";
    private const string UpstreamSelf = "\"self\":{\"href\":\"http://upstream.internal/templates/t-1\"}";

    [Theory]
    [InlineData("\"archive\":{\"href\":\"http://upstream.internal/templates/t-1\"}", true)]
    [InlineData("\"self\":{\"href\":\"http://upstream.internal/templates/t-1\"}", false)]
    [InlineData("", false)]
    public async Task Content_shows_the_gated_link_only_where_the_upstream_wrote_its_own(string upstreamLinks, bool shown)
    {
        var body = await SendAsync(HttpMethod.Get, "gateway-gating/templates/t-1", HttpStatusCode.OK, Template(upstreamLinks));

        AssertArchiveLink(body.GetProperty("$links"), shown);
    }

    [Theory]
    [InlineData("\"archive\":{\"href\":\"http://upstream.internal/templates/t-1\"}", true)]
    [InlineData("", false)]
    public async Task A_created_resource_shows_the_gated_link_only_where_the_upstream_wrote_its_own(string upstreamLinks, bool shown)
    {
        // An empty $links on a 201 used to be taken for one the upstream had never checked, and showed the link.
        var body = await SendAsync(HttpMethod.Post, "gateway-gating/duplicates", HttpStatusCode.Created, Template(upstreamLinks));

        AssertArchiveLink(body.GetProperty("$links"), shown);
    }

    [Theory]
    [InlineData("\"archive\":{\"href\":\"http://upstream.internal/templates/t-1\"}", true)]
    [InlineData("", false)]
    public async Task A_resource_events_data_shows_the_gated_link_only_where_the_upstream_wrote_its_own(string upstreamLinks, bool shown)
    {
        var body = await SendAsync(
            HttpMethod.Put,
            "gateway-openapi/templates/t-1",
            HttpStatusCode.OK,
            $$"""{"$object":"event","eventId":"template.updated","changeType":"Updated","resourceObject":"template","href":"{{Upstream}}templates/t-1","data":{{Template(upstreamLinks)}}}""");

        AssertArchiveLink(body.GetProperty("data").GetProperty("$links"), shown);
    }

    [Fact]
    public async Task A_created_resources_location_is_never_the_upstreams()
    {
        // The gateway links no self here, so the one the resource was read with used to become the Location.
        await SendAsync(HttpMethod.Post, "gateway-gating/duplicates", HttpStatusCode.Created, Template(UpstreamSelf));
    }

    [Fact]
    public async Task A_created_events_location_is_never_the_upstreams()
    {
        await SendAsync(
            HttpMethod.Put,
            "gateway-openapi/templates/t-1",
            HttpStatusCode.Created,
            $$"""{"$object":"event","eventId":"template.created","changeType":"Created","resourceObject":"template","data":{{Template(UpstreamSelf)}}}""");
    }

    [Fact]
    public async Task A_not_found_results_content_never_carries_an_upstream_href()
    {
        await SendAsync(
            HttpMethod.Get,
            "gateway-gating/templates/t-1",
            HttpStatusCode.NotFound,
            Template(UpstreamSelf));
    }

    [Fact]
    public async Task A_handler_that_adds_a_link_it_read_passes_it_on_and_no_other()
    {
        var body = await SendAsync(
            HttpMethod.Get,
            "gateway-gating/passed-through/t-1",
            HttpStatusCode.OK,
            Template("\"download\":{\"href\":\"http://files.example/t-1\"},\"preview\":{\"href\":\"http://upstream.internal/templates/t-1/preview\"}"));

        var links = body.GetProperty("$links");
        links.GetProperty("download").GetProperty("href").GetString().Should().Be("http://files.example/t-1");
        links.TryGetProperty("preview", out _).Should().BeFalse();
    }

    private static void AssertArchiveLink(JsonElement links, bool shown)
    {
        links.TryGetProperty("archive", out var archive).Should().Be(shown);

        if (shown)
        {
            archive.GetProperty("href").GetString().Should().EndWith("/api/gateway-gating/templates/t-1/archive");
        }
    }

    private static string Template(string links)
    {
        return $$"""{"$object":"template","$links":{{{links}}},"id":"t-1","name":"T","htmlSource":"","plainTextSource":""}""";
    }

    private static async Task<JsonElement> SendAsync(HttpMethod method, string path, HttpStatusCode status, string upstreamJson)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IResourceExpander, TestDepartmentExpander>();
        builder.Services.AddIntegrationTestBlueprintApi(static blueprint => blueprint.AddResourceAuthorizationProvider<PermitAllResourceAuthorizationProvider>());
        builder.Services.AddBlueprintClient<GatewayGatingTemplateApi, GatewayGatingTemplateApi>(static (_, client) => client.BaseAddress = new Uri(Upstream))
            .ConfigurePrimaryHttpMessageHandler(() => new CannedHandler(status, upstreamJson));
        builder.Services.AddBlueprintClient<GatewayOpenApiTemplateApi, GatewayOpenApiTemplateApi>(static (_, client) => client.BaseAddress = new Uri(Upstream))
            .ConfigurePrimaryHttpMessageHandler(() => new CannedHandler(status, upstreamJson));

        await using var app = builder.Build();
        app.MapBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>("api/");
        await app.StartAsync();

        using var client = new System.Net.Http.HttpClient { BaseAddress = new Uri(app.Urls.First().TrimEnd('/') + "/") };
        using var request = new HttpRequestMessage(method, "api/" + path);

        if (method != HttpMethod.Get)
        {
            request.Content = JsonContent.Create(new { id = "t-1", name = "T", htmlSource = "h", plainTextSource = "p" });
        }

        using var response = await client.SendAsync(request);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, text);
        text.Should().NotContain(Upstream, "no href the upstream wrote leaves the gateway");
        response.Headers.ToString().Should().NotContain(Upstream, "nor does it in a header");

        using var document = JsonDocument.Parse(text);

        return document.RootElement.Clone();
    }

    private sealed class CannedHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }
}

/// <summary>The upstream template service, as the gated gateway operations below forward to it.</summary>
[BlueprintClient]
[BlueprintClientInclude(typeof(GetTemplateQuery))]
[BlueprintClientInclude(typeof(ArchiveTemplateCommand))]
[BlueprintClientInclude(typeof(DuplicateTemplateCommand))]
internal partial class GatewayGatingTemplateApi;

/// <summary>Reads a template upstream.</summary>
[Expose<GetTemplateQuery>]
[AllowAnonymous]
[RootLink("/gateway-gating/templates/{Id}")]
[HttpGet]
public partial class GetGatewayGatingTemplateQuery : IQuery<Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>;

/// <summary>Archives a template upstream: the operation whose link is gated.</summary>
[Expose<ArchiveTemplateCommand>]
[AllowAnonymous]
[Link(typeof(TemplateApiResource), "/gateway-gating/templates/{Id}/archive", Rel = "archive")]
public partial class ArchiveGatewayGatingTemplateCommand : ICommand<KeyOnlyResourceEventResult>;

/// <summary>Duplicates a template upstream.</summary>
[Expose<DuplicateTemplateCommand>]
[AllowAnonymous]
[RootLink("/gateway-gating/duplicates")]
[HttpPost]
public partial class DuplicateGatewayGatingTemplateCommand : ICommand<CreatedResult<TemplateApiResource>>;

/// <summary>Reads a template upstream with a hand-written handler, passing its <c>download</c> link on as it is.</summary>
[AllowAnonymous]
[RootLink("/gateway-gating/passed-through/{Id}")]
[HttpGet]
public partial class GetPassedThroughTemplateQuery : IQuery<TemplateApiResource>
{
    /// <summary>Gets or sets the template to read.</summary>
    public string Id { get; set; } = string.Empty;

    public static async Task<TemplateApiResource> Handle(GetPassedThroughTemplateQuery query, ApiOperationContext context, CancellationToken cancellationToken)
    {
        var upstream = await BlueprintClientTransport.Create<GatewayGatingTemplateApi>(context.ServiceProvider)
            .ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(
                context,
                new GetTemplateQuery { Id = query.Id },
                cancellationToken: cancellationToken);
        var template = upstream.AsT1.Content;

        template.AddLink("download", template.Links["download"]);

        return template;
    }
}
