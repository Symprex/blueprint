using System.Net;
using System.Text.Json;
using Blueprint.EndToEnd.Tests.SampleSystem;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// <c>[Expose&lt;TInner&gt;]</c> on real Kestrel (Symprex/blueprint#65): the sample gateway's reads are declared only as
/// <c>[Expose&lt;GetTemplateQuery&gt;]</c> and <c>[Expose&lt;GetTemplatesQuery&gt;]</c> partial classes, with no properties
/// and no handler of their own, and answer with the inner service's resource and the gateway's own links.
/// </summary>
[Collection(SampleSystemCollection.Name)]
public sealed class GatewayExposeTests(SampleSystemFixture system)
{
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
    public async Task An_exposed_delete_whose_inner_event_has_no_data_carries_the_gateways_href_for_the_resource()
    {
        // Symprex/blueprint#188: the inner service answers with a ResourceDeleted<T> made from a self query, which it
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
