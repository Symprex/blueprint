using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Blueprint.Authorization;
using Blueprint.EndToEnd.Tests.SampleSystem;
using Blueprint.HttpClient;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Api;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Sample.Gateway;
using Blueprint.SourceGenerator.Sample.Gateway.Api;
using Blueprint.SourceGenerator.Sample.Gateway.Contract.Api;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// <c>[Expose&lt;TInner&gt;]</c> on real Kestrel (Symprex/blueprint#65): the sample gateway's reads are declared only as
/// <c>[Expose&lt;GetTemplateQuery&gt;]</c> and <c>[Expose&lt;GetTemplatesQuery&gt;]</c> partial classes, with no properties
/// and no handler of their own, and answer with the inner service's resource and the gateway's own links, each link to an
/// exposed operation shown only where the inner service showed the inner operation's own.
/// </summary>
[Collection(SampleSystemCollection.Name)]
public sealed class GatewayExposeTests(SampleSystemFixture system)
{
    /// <summary>
    /// An archived template as the inner service writes it: every link it shows the caller but the one its
    /// <c>ArchiveTemplateLinkChecker</c> hides.
    /// </summary>
    private const string ArchivedTemplateJson = """
        {
            "$links": {
                "self": { "href": "http://inner.example/api/templates/t-archived" },
                "discard": { "href": "http://inner.example/api/templates/t-archived/discard" }
            },
            "id": "t-archived",
            "name": "Archived",
            "isArchived": true
        }
        """;

    [Fact]
    public async Task The_exposed_op_returns_the_inner_resource_with_gateway_links()
    {
        var id = await this.SeedTemplateAsync("Exposed Template");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.GetAsync($"gateway/templates/{id}");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);

        // The inner resource, not a gateway-shaped copy: the sources are only on the inner TemplateApiResource.
        body.RootElement.GetProperty("id").GetString().Should().Be(id);
        body.RootElement.GetProperty("name").GetString().Should().Be("Exposed Template");
        body.RootElement.GetProperty("htmlSource").GetString().Should().Be("<p>Exposed Template</p>");

        // Links the gateway wrote from its own [SelfLink], never the inner service's.
        var links = body.RootElement.GetProperty("$links");
        links.GetProperty("self").GetProperty("href").GetString()
            .Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{id}").ToString());
        links.EnumerateObject().Select(static link => link.Value.GetProperty("href").GetString())
            .Should().OnlyContain(href => href!.StartsWith(system.Gateway.BaseAddress + "gateway/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_exposed_ops_link_shows_on_a_forwarded_template_only_where_the_inner_service_showed_its_own()
    {
        // The inner service's ArchiveTemplateLinkChecker hides its archive link on an archived template. The gateway restates
        // no such check: its own archive link is gated on the rels the inner service wrote on the template it forwarded.
        var unarchived = this.SeedTemplateInStore("Unarchived Template");
        var archived = this.SeedTemplateInStore("Archived Template", isArchived: true);

        // The control: the inner service itself shows its link on the one and hides it on the other.
        LinksOf(await this.GetInnerJsonAsync($"api/templates/{unarchived}")).Should().ContainKey("archive");
        LinksOf(await this.GetInnerJsonAsync($"api/templates/{archived}")).Should().NotContainKey("archive");

        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var shown = LinksOf(await GetJsonAsync(caller, $"gateway/templates/{unarchived}"));
        var hidden = LinksOf(await GetJsonAsync(caller, $"gateway/templates/{archived}"));

        shown.Should().ContainKey("archive")
            .WhoseValue.Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{unarchived}/archive").ToString());
        hidden.Should().NotContainKey("archive");

        // Only the link the inner service hid: the archived template's other gated links, which it wrote, still show.
        hidden.Should().ContainKeys("self", "discard");
    }

    [Fact]
    public async Task An_exposed_op_that_ignores_upstream_links_shows_its_link_on_a_template_the_inner_service_hid_its_own_on()
    {
        var archived = this.SeedTemplateInStore("Archived Template For The Ungated Link", isArchived: true);
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var links = LinksOf(await GetJsonAsync(caller, $"gateway/templates/{archived}"));

        // The gated archive link is hidden with the inner service's, the opted-out one is not.
        links.Should().NotContainKey("archive");
        links.Should().ContainKey("archive-anyway")
            .WhoseValue.Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{archived}/archive-anyway").ToString());
    }

    [Fact]
    public async Task Each_template_of_an_exposed_list_shows_the_link_where_the_inner_service_showed_it_on_that_template()
    {
        var unarchived = this.SeedTemplateInStore("Listed Unarchived Template");
        var archived = this.SeedTemplateInStore("Listed Archived Template", isArchived: true);
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var text = await GetJsonAsync(caller, "gateway/templates");

        using var body = JsonDocument.Parse(text);
        var linksById = body.RootElement.EnumerateArray()
            .ToDictionary(static t => t.GetProperty("id").GetString()!, static t => LinksOf(t.GetRawText()));
        linksById[unarchived].Should().ContainKey("archive")
            .WhoseValue.Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{unarchived}/archive").ToString());
        linksById[archived].Should().NotContainKey("archive");
        linksById[archived].Should().ContainKey("self");
    }

    [Fact]
    public async Task A_template_held_in_a_forwarded_resources_property_shows_the_link_where_the_inner_service_showed_it()
    {
        var unarchived = this.SeedTemplateInStore("Nested Unarchived Template");
        var archived = this.SeedTemplateInStore("Nested Archived Template", isArchived: true);

        // The control: the inner service checks the links of a template it reaches through the list's property.
        TemplateLinks(await this.GetInnerJsonAsync("api/template-list"))[unarchived].Should().ContainKey("archive");
        TemplateLinks(await this.GetInnerJsonAsync("api/template-list"))[archived].Should().NotContainKey("archive");

        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var text = await GetJsonAsync(caller, "gateway/template-list");

        var links = TemplateLinks(text);
        links[unarchived].Should().ContainKey("archive")
            .WhoseValue.Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{unarchived}/archive").ToString());
        links[archived].Should().NotContainKey("archive");
        links[archived].Should().ContainKey("self");
        text.Should().NotContain(system.Inner.BaseAddress.ToString(), "no link the inner service wrote leaves the gateway");

        static Dictionary<string, Dictionary<string, string>> TemplateLinks(string json)
        {
            using var body = JsonDocument.Parse(json);

            return body.RootElement.GetProperty("templates").EnumerateArray()
                .ToDictionary(static t => t.GetProperty("id").GetString()!, static t => LinksOf(t.GetRawText()));
        }
    }

    [Fact]
    public async Task The_gateways_archive_link_archives_the_template_through_the_inner_service()
    {
        var id = this.SeedTemplateInStore("Archived Through The Gateway");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        var href = LinksOf(await GetJsonAsync(caller, $"gateway/templates/{id}"))["archive"];

        var response = await caller.DeleteAsync(href);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());
        (await inner.GetAsync($"api/templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The tests below ask the running gateway's own link authorisation, as its link generation does for each link, about a
    // resource a client's transport forwarded: the edges of the gating no sample operation reaches.
    [Fact]
    public async Task A_resource_no_client_read_is_decided_by_the_gateways_checks_alone()
    {
        var archive = this.GatewayOperation<ArchiveGatewayTemplateCommand>();

        // The control: the same template, as the forward reads it from an inner service that wrote no archive link, hides it.
        (await this.CanShowLinkAsync(archive, await ForwardAsync<TemplateServiceApi, TemplateApiResource>(ArchivedTemplateJson))).Should().BeFalse();

        // Built in the gateway rather than read upstream, or no resource at all, as a listing asks: no evidence, so today's link.
        (await this.CanShowLinkAsync(archive, new TemplateApiResource { Id = "t-archived", IsArchived = true })).Should().BeTrue();
        (await this.CanShowLinkAsync(archive, resource: null)).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"$links":{},"id":"t-1"}""", false)]
    [InlineData("""{"$links":{"archive":{"href":"http://inner.example/api/templates/t-1/archive"}},"id":"t-1"}""", true)]
    [InlineData("""{"id":"t-1"}""", true)]
    [InlineData("""{"$links":null,"id":"t-1"}""", true)]
    public async Task Links_the_inner_service_wrote_none_of_hide_the_link_and_no_links_at_all_leave_it_to_the_gateway(string json, bool shown)
    {
        // Every Blueprint service checks the links of every resource it writes, so an empty $links says each was hidden,
        // whatever the response's status. One left out says nothing.
        var archive = this.GatewayOperation<ArchiveGatewayTemplateCommand>();

        (await this.CanShowLinkAsync(archive, await ForwardAsync<TemplateServiceApi, TemplateApiResource>(json))).Should().Be(shown);
    }

    [Fact]
    public async Task A_resource_is_judged_on_the_links_it_was_read_with_whichever_client_read_it_and_whatever_was_added_since()
    {
        var archive = this.GatewayOperation<ArchiveGatewayTemplateCommand>();
        var template = await ForwardAsync<AnotherServiceApi, TemplateApiResource>(ArchivedTemplateJson);

        (await this.CanShowLinkAsync(archive, template)).Should().BeFalse("nothing says which service wrote it, which BPGW040 warns of");

        template.AddLink("archive", new Link { Href = "/gateway/templates/t-archived/archive" });

        (await this.CanShowLinkAsync(archive, template)).Should().BeFalse("the gateway's own link is no evidence of the inner service's");
    }

    [Fact]
    public async Task A_resource_of_a_type_the_inner_operation_links_none_of_is_decided_by_the_gateways_checks_alone()
    {
        // GetGatewayTemplateQuery self-links GatewayTemplateResource too, but its inner GetTemplateQuery self-links only
        // TemplateApiResource: the inner service cannot vouch for the one, however it was read, and can for the other.
        var get = this.GatewayOperation<GetGatewayTemplateQuery>();

        (await this.CanShowLinkAsync(get, await ForwardAsync<TemplateServiceApi, TemplateApiResource>("""{"$links":{},"id":"t-unlinked"}"""))).Should().BeFalse();
        (await this.CanShowLinkAsync(get, await ForwardAsync<TemplateServiceApi, GatewayTemplateResource>("""{"$links":{},"id":"t-unlinked","name":"Unlinked"}"""))).Should().BeTrue();
    }

    [Fact]
    public async Task Any_one_of_the_inner_operations_rels_for_the_resource_type_shows_the_link()
    {
        var archive = this.GatewayOperation<ArchiveGatewayTemplateCommand>();
        var template = await ForwardAsync<TemplateServiceApi, TemplateApiResource>(ArchivedTemplateJson);

        // An inner operation that links a template under two rels, of which the service wrote only the second.
        var linkedTwice = new ApiOperationDescriptor(typeof(ArchiveGatewayTemplateCommand), archive.Name, "test");
        linkedTwice.SetFeatureData(new UpstreamLinkGateFeatureData(
            typeof(TemplateServiceApi),
            ImmutableDictionary<Type, ImmutableArray<string>>.Empty.Add(typeof(TemplateApiResource), ["archive", "self"])));

        (await this.CanShowLinkAsync(archive, template)).Should().BeFalse();
        (await this.CanShowLinkAsync(linkedTwice, template)).Should().BeTrue();
    }

    [Fact]
    public async Task An_exposed_delete_whose_inner_event_has_no_data_carries_the_gateways_href_for_the_resource()
    {
        // Symprex/blueprint#188: the inner service answers with a ResourceDeleted<T> made from a URL, which it
        // writes with its own href and no data. A forwarded one used to come back with no href at all, where a hand-written
        // gateway handler's own ResourceDeleted<T> carried the gateway's, which clients evict their cache by.
        var id = await this.SeedTemplateAsync("Discarded Template");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.DeleteAsync($"gateway/templates/{id}/discard");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("changeType").GetString().Should().Be("Deleted");
        body.RootElement.TryGetProperty("data", out _).Should().BeFalse();
        body.RootElement.TryGetProperty("href", out var href).Should().BeTrue(text);
        href.GetString().Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{id}").ToString());

        using var inner = system.Inner.CreateClient(system.CreateCallerToken());
        (await inner.GetAsync($"api/templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("inner")]
    [InlineData("gateway")]
    public async Task A_caller_without_template_write_is_refused_the_discard_and_the_template_survives(string route)
    {
        // DiscardTemplateCommand deletes as ArchiveTemplateCommand does, so it owes the same template:write requirement.
        var id = await this.SeedTemplateAsync("Undiscarded Template");
        var (app, path) = route == "inner" ? (system.Inner, $"api/templates/{id}/discard") : (system.Gateway, $"gateway/templates/{id}/discard");
        using var caller = app.CreateClient(system.CreateCallerToken("template:read"));

        var response = await caller.DeleteAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync());
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());
        (await inner.GetAsync($"api/templates/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_exposed_op_answers_the_inner_not_found_result_as_its_own_404()
    {
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.GetAsync("gateway/templates/no-such-exposed-template");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_exposed_get_with_the_inner_route_value_in_its_query_string_reaches_the_inner_path_route()
    {
        // FindGatewayTemplateQuery's route has no {Id}; the inner GetTemplateQuery's does, so the forward sends the
        // query-string value as the inner path segment (#161).
        var id = await this.SeedTemplateAsync("Found By Query Template");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.GetAsync($"gateway/templates/find?id={Uri.EscapeDataString(id)}");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("id").GetString().Should().Be(id);
        body.RootElement.GetProperty("name").GetString().Should().Be("Found By Query Template");
    }

    [Fact]
    public async Task The_exposed_list_returns_the_inner_resources()
    {
        await this.SeedTemplateAsync("Exposed Listed Template");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.GetAsync("gateway/templates");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.EnumerateArray()
            .Should().Contain(static t => t.GetProperty("name").GetString() == "Exposed Listed Template"
                && t.GetProperty("htmlSource").GetString() == "<p>Exposed Listed Template</p>");
    }

    [Fact]
    public async Task An_exposed_command_reads_every_contributed_property_from_a_json_body_the_apps_context_cannot_describe()
    {
        // The gateway binds JSON through GatewayBlueprintAppJsonContext, which is source-generated, and so has no metadata for
        // MergeFields or Recipient: Blueprint emits both into the gateway operation, where STJ's generator cannot see them, and
        // the context lists neither the dictionary nor the nested recipient type.
        var context = Blueprint.SourceGenerator.Sample.Gateway.GatewayBlueprintAppJsonContext.Default;
        context.GetTypeInfo(typeof(Blueprint.SourceGenerator.Sample.Contract.Api.TemplatePreviewRecipient)).Should().BeNull();
        context.GetTypeInfo(typeof(Dictionary<string, string>)).Should().BeNull();

        var id = await this.SeedTemplateAsync("Preview {{FirstName}} {{LastName}} for {{Recipient.Name}} at {{Recipient.Email}}");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        using var pipelines = new PipelineRecorder();

        var response = await caller.PostAsync(
            $"gateway/templates/{id}/preview",
            JsonBody("""
                {
                    "mergeFields": { "FirstName": "Ada", "LastName": "Lovelace", "recipient.name": "Eve" },
                    "recipient": { "name": "Charles Babbage", "email": "charles@example.com" }
                }
                """));

        // The recipient wins over a merge field naming it in another case: placeholders match ignoring case, and the merge
        // field used to stay beside the recipient's value and fill {{Recipient.Name}} first.
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("templateId").GetString().Should().Be(id);
        body.RootElement.GetProperty("renderedHtml").GetString()
            .Should().Be("<p>Preview Ada Lovelace for Charles Babbage at charles@example.com</p>");
        body.RootElement.GetProperty("renderedPlainText").GetString()
            .Should().Be("Preview Ada Lovelace for Charles Babbage at charles@example.com");

        // The control for the refusal test below: a forwarded request runs the inner pipeline.
        pipelines.Count("PreviewGatewayTemplateCommandPipeline").Should().Be(1);
        pipelines.Count("PreviewTemplateCommandPipeline").Should().Be(1);
    }

    [Fact]
    public async Task An_exposed_command_whose_json_body_does_not_bind_is_refused_before_it_is_forwarded()
    {
        var id = await this.SeedTemplateAsync("Malformed Preview");
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        using var pipelines = new PipelineRecorder();

        var response = await caller.PostAsync(
            $"gateway/templates/{id}/preview",
            JsonBody("""{ "recipient": "not an object" }"""));

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain("TemplatePreviewRecipient");
        pipelines.Count("PreviewGatewayTemplateCommandPipeline").Should().Be(1);
        pipelines.Count("PreviewTemplateCommandPipeline").Should().Be(0);
    }

    [Fact]
    public void Each_exposed_op_instance_starts_from_its_own_copy_of_a_mutable_inner_default()
    {
        var first = new Blueprint.SourceGenerator.Sample.Gateway.Api.PreviewGatewayTemplateCommand();
        var second = new Blueprint.SourceGenerator.Sample.Gateway.Api.PreviewGatewayTemplateCommand();

        first.MergeFields["FirstName"] = "Ada";

        second.MergeFields.Should().BeEmpty();
        second.MergeFields.Should().NotBeSameAs(first.MergeFields);
    }

    [Fact]
    public async Task An_exposed_ops_OpenAPI_parameters_equal_the_inner_ops()
    {
        using var gateway = system.Gateway.CreateClient(system.CreateCallerToken());
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());

        var exposed = await FindParametersAsync(gateway, "gateway/.blueprint/openapi.json", "/templates/{id}");
        var original = await FindParametersAsync(inner, "api/.blueprint/openapi.json", "/templates/{id}");

        exposed.Should().NotBeEmpty();
        exposed.Should().Equal(original);
    }

    /// <summary>
    /// Records the Blueprint pipelines both in-process apps start while it is open, so a test can tell whether the gateway
    /// forwarded a request to the inner app. Every test that uses the sample system is in one collection, which xUnit runs
    /// serially, so no other test's pipeline starts meanwhile.
    /// </summary>
    internal sealed class PipelineRecorder : IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _started = new();
        private readonly System.Diagnostics.ActivityListener _listener;

        public PipelineRecorder()
        {
            this._listener = new System.Diagnostics.ActivityListener
            {
                ShouldListenTo = static source => source.Name == "Blueprint",
                Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                    System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => this._started.Enqueue(activity.OperationName),
            };
            System.Diagnostics.ActivitySource.AddActivityListener(this._listener);
        }

        public int Count(string pipeline)
        {
            return this._started.Count(started => started == pipeline);
        }

        public void Dispose()
        {
            this._listener.Dispose();
        }
    }

    private static StringContent JsonBody(string json)
    {
        return new StringContent(json, System.Text.Encoding.UTF8, "application/json");
    }

    internal static async Task<string> GetJsonAsync(System.Net.Http.HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        return text;
    }

    /// <summary>
    /// The <c>$links</c> of a resource, as rel to href; empty when it has none.
    /// </summary>
    /// <param name="json">The resource as JSON.</param>
    /// <returns>The links' hrefs, by rel.</returns>
    internal static Dictionary<string, string> LinksOf(string json)
    {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.TryGetProperty("$links", out var links)
            ? links.EnumerateObject().ToDictionary(static link => link.Name, static link => link.Value.GetProperty("href").GetString()!)
            : [];
    }

    private async Task<string> GetInnerJsonAsync(string path)
    {
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());

        return await GetJsonAsync(inner, path);
    }

    /// <summary>
    /// Creates a template directly in the inner app's store, archived or not, and returns its id. Archived in the store
    /// because no inner operation archives a template in place: the archive command removes it. Created there, never by the
    /// create command, because the store holds the instance it serves, and the links a response writes on it stay on it:
    /// the create response's would otherwise be the links every later read of the template answers with.
    /// </summary>
    private string SeedTemplateInStore(string name, bool isArchived = false)
    {
        var template = system.Inner.Services.GetRequiredService<TemplateStore>().Create(name, $"<p>{name}</p>", name);
        template.IsArchived = isArchived;

        return template.Id;
    }

    private ApiOperationDescriptor GatewayOperation<TOperation>()
    {
        return system.Gateway.Services.GetRequiredService<GatewayBlueprintApp>().FindOperation(typeof(TOperation));
    }

    /// <summary>
    /// Forwards a <see cref="GetTemplateQuery"/> through the transport of <typeparamref name="TClient"/>, made as a gateway's
    /// forward makes it, to an upstream that answers <paramref name="json"/>, and returns the resource it read.
    /// </summary>
    /// <typeparam name="TClient">The client whose transport reads the resource.</typeparam>
    /// <typeparam name="T">The type the resource is read as.</typeparam>
    /// <param name="json">The resource as the upstream answers it.</param>
    /// <returns>The resource, as read.</returns>
    internal static async Task<T> ForwardAsync<TClient, T>(string json)
        where TClient : class, IBlueprintClient<TClient>
        where T : ApiResource
    {
        var services = new ServiceCollection();
        services.AddBlueprintClient<TClient, TClient>(static (_, client) => client.BaseAddress = new Uri("http://inner.example/api/"))
            .ConfigurePrimaryHttpMessageHandler(() => new JsonAnswer(json));
        await using var provider = services.BuildServiceProvider();

        return await BlueprintClientTransport.Create<TClient>(provider).ForwardAsync<GetTemplateQuery, T>(new GetTemplateQuery { Id = "t-archived" });
    }

    /// <summary>
    /// Asks the gateway whether it would write a link to <paramref name="descriptor"/> on <paramref name="resource"/>, in a
    /// scope of its own, as one request's link generation asks.
    /// </summary>
    private async Task<bool> CanShowLinkAsync(ApiOperationDescriptor descriptor, object? resource)
    {
        await using var scope = system.Gateway.Services.CreateAsyncScope();
        var context = new ApiOperationContext(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<GatewayBlueprintApp>(), descriptor, CancellationToken.None);

        var result = await scope.ServiceProvider.GetRequiredService<IApiAuthoriserAggregator>().CanShowLinkAsync(context, descriptor, resource);

        return result.IsAllowed;
    }

    /// <summary>
    /// Stands in for the <c>[BlueprintClient]</c> of a service other than the template service, made as a generated client is.
    /// </summary>
    private sealed class AnotherServiceApi : IBlueprintClient<AnotherServiceApi>
    {
        public static AnotherServiceApi Create(IServiceProvider services, BlueprintHttpClient client)
        {
            return new AnotherServiceApi();
        }
    }

    /// <summary>
    /// An upstream that answers every request with a 200 and the same JSON body.
    /// </summary>
    private sealed class JsonAnswer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private static async Task<List<string>> FindParametersAsync(System.Net.Http.HttpClient client, string documentPath, string path)
    {
        var response = await client.GetAsync(documentPath);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        using var document = JsonDocument.Parse(text);
        var paths = document.RootElement.GetProperty("paths");
        var names = paths.EnumerateObject().Select(static p => p.Name).ToList();
        var name = names.Should().ContainSingle(n => string.Equals(n, path, StringComparison.OrdinalIgnoreCase), string.Join(", ", names)).Which;
        var operation = paths.GetProperty(name).GetProperty("get");

        return operation.TryGetProperty("parameters", out var parameters)
            ? parameters.EnumerateArray().Select(static p => p.GetRawText()).ToList()
            : [];
    }

    [Fact]
    public async Task An_exposed_command_passes_the_callers_idempotency_key_on_so_a_repeat_gets_the_first_answer()
    {
        // Symprex/blueprint#120: the gateway binds Idempotency-Key from its caller's header onto the inner command's
        // [FromHeader] property, and the client used to send that property nowhere, so the inner service refused the
        // forward as having no key.
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        var key = Guid.NewGuid().ToString("N");

        var first = await PostExportAsync(caller, key);
        var repeat = await PostExportAsync(caller, key);
        var other = await PostExportAsync(caller, Guid.NewGuid().ToString("N"));

        repeat.Should().Be(first, "a repeat of the same key is answered from the inner service's idempotency record");
        other.Should().NotBe(first, "another key starts another job");

        static async Task<string> PostExportAsync(System.Net.Http.HttpClient caller, string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "gateway/templates/export-jobs") { Content = JsonContent.Create(new { nameFilter = "x" }) };
            request.Headers.Add("Idempotency-Key", key);

            using var response = await caller.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);

            using var body = JsonDocument.Parse(text);
            return body.RootElement.GetProperty("jobId").GetString()!;
        }
    }

    [Theory]
    [InlineData("key\twith-a-tab")]
    [InlineData(null)]
    public async Task A_header_that_is_not_an_IdempotencyKey_is_refused_by_the_gateway_with_the_invalid_key_problem(string? key)
    {
        // #250: the inner command declares its key as an IdempotencyKey, and the gateway's copy keeps the type, so the
        // gateway's own binding answers a header that is not a key, before anything is forwarded. Null stands for a key of
        // 256 characters, one over the limit.
        key ??= new string('k', 256);
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        using var request = new HttpRequestMessage(HttpMethod.Post, "gateway/templates/export-jobs") { Content = JsonContent.Create(new { nameFilter = "x" }) };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        using var response = await caller.SendAsync(request);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_invalid");
    }

    [Fact]
    public async Task A_key_reused_for_a_different_request_reaches_the_gateways_caller_as_the_reused_key_problem()
    {
        // Symprex/blueprint#235: the inner service answers 422 idempotency_key_reused, which the client used to read as a
        // validation failure, so the gateway's caller got an empty validation problem instead.
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());
        var key = Guid.NewGuid().ToString("N");

        using var first = await PostExportAsync(caller, key, "first");
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());

        using var reused = await PostExportAsync(caller, key, "changed");

        var text = await reused.Content.ReadAsStringAsync();
        reused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, text);
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_reused");
        problem.RootElement.TryGetProperty("errors", out _).Should().BeFalse(text);

        static Task<HttpResponseMessage> PostExportAsync(System.Net.Http.HttpClient caller, string key, string nameFilter)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "gateway/templates/export-jobs") { Content = JsonContent.Create(new { nameFilter }) };
            request.Headers.Add("Idempotency-Key", key);

            return caller.SendAsync(request);
        }
    }

    [Fact]
    public async Task An_exposed_lone_accepted_result_is_answered_as_the_inner_job_with_202()
    {
        // Symprex/blueprint#262: the forward used to read the upstream's 202 body as the AcceptedResult wrapper, not as its
        // content, so making the result threw and the gateway answered 500.
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.PostAsJsonAsync("gateway/templates/exports", new { nameFilter = "x" });

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("jobId").GetString().Should().NotBeNullOrEmpty();
        body.RootElement.GetProperty("estimatedSeconds").GetInt32().Should().Be(30);
    }

    [Fact]
    public async Task An_exposed_lone_created_result_is_answered_as_the_inner_copy_with_201_and_gateway_links()
    {
        var id = await this.SeedTemplateAsync("Duplicated Template " + Guid.NewGuid().ToString("N"));
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.PostAsJsonAsync("gateway/templates/duplicates", new { id });

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, text);
        using var body = JsonDocument.Parse(text);
        var copyId = body.RootElement.GetProperty("id").GetString();
        copyId.Should().NotBe(id);
        body.RootElement.GetProperty("name").GetString().Should().StartWith("Duplicated Template ");

        // The link step links a created result's content as it does a bare resource: the gateway's own links, never the
        // inner service's, which the content arrived with.
        var links = body.RootElement.GetProperty("$links");
        links.GetProperty("self").GetProperty("href").GetString()
            .Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{copyId}").ToString());
        links.EnumerateObject().Select(static link => link.Value.GetProperty("href").GetString())
            .Should().OnlyContain(href => href!.StartsWith(system.Gateway.BaseAddress + "gateway/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_exposed_lone_ok_result_is_answered_as_the_inner_template_with_200_and_gateway_links()
    {
        var name = "Named Template " + Guid.NewGuid().ToString("N");
        var id = await this.SeedTemplateAsync(name);
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.GetAsync($"gateway/templates/by-name?name={Uri.EscapeDataString(name)}");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("id").GetString().Should().Be(id);
        body.RootElement.GetProperty("$links").GetProperty("self").GetProperty("href").GetString()
            .Should().Be(new Uri(system.Gateway.BaseAddress, $"gateway/templates/{id}").ToString());
    }

    /// <summary>
    /// Creates a template directly in the inner app, over its own socket, and returns its id.
    /// </summary>
    private async Task<string> SeedTemplateAsync(string name)
    {
        using var inner = system.Inner.CreateClient(system.CreateCallerToken());
        var response = await inner.PostAsJsonAsync(
            "api/templates",
            new { name, htmlSource = $"<p>{name}</p>", plainTextSource = name });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"seeding should succeed, but the inner app returned {response.StatusCode}: {body}");

        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").GetProperty("id").GetString()!;
    }
}
