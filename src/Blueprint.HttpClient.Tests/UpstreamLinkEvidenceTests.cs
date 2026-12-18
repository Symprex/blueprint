using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Microsoft.Extensions.Options;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// The transport of a <c>[BlueprintClient]</c>, whether a gateway's forward made it (<see cref="BlueprintClientTransport.Create{TClient}"/>)
/// or <c>AddBlueprintClient</c> did, records the rels of the <c>$links</c> the upstream wrote and the client that read them,
/// as <see cref="ApiResource.UpstreamLinkEvidence"/>, on each resource it reads where the upstream checks links (the content
/// it answers and a collection's items, as <c>LinkGeneratorHandler</c> walks them) and on no other, and still never populates
/// <see cref="ApiResource.Links"/> from JSON.
/// </summary>
/// <remarks>
/// Every expected rel is one the response written here carries, and every expected client the one the test read through, so
/// that a transport recording the wrong resource's rels, or another client's, fails.
/// </remarks>
public sealed class UpstreamLinkEvidenceTests
{
    private static readonly Uri _baseAddress = new("https://upstream.example.test/api/");

    [Fact]
    public async Task A_forward_records_the_rels_the_upstream_wrote_and_the_client_that_read_them_without_populating_links()
    {
        await using var provider = CreateProvider(static _ => Json(
            HttpStatusCode.OK,
            """{"$object":"template","$links":{"self":{"href":"https://inner.internal/api/templates/t-1","type":"template"},"archive":{"href":"https://inner.internal/api/templates/t-1/archive","type":"template"}},"id":"t-1","name":"Linked"}"""));

        var result = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(new GetTemplateQuery { Id = "t-1" });

        var template = result.AsT1.Content;
        template.Links.Should().BeEmpty("the upstream's links name its own host, and are never read from JSON");
        var evidence = EvidenceOf(template);
        evidence.Client.Should().Be(typeof(SampleContractApi));
        evidence.Rels.Should().BeEquivalentTo("self", "archive");
        evidence.HasRel("archive").Should().BeTrue();
        evidence.HasRel("Archive").Should().BeFalse("a rel is a $links key, compared ordinally");
    }

    [Fact]
    public async Task A_resource_held_in_a_property_records_nothing_as_its_host_never_checks_links_on_one()
    {
        // A host links the content it answers and the items of a collection (LinkGeneratorHandler), never a resource held in
        // a property, which it writes with "$links":{} whatever its link checkers would say: no evidence a link was hidden.
        await using var provider = CreateProvider(static _ => Json(
            HttpStatusCode.OK,
            """{"$links":{"self":{"href":"/t-1"},"archive":{"href":"/t-1/archive"}},"id":"t-1","owner":{"id":"o-1","value":{"$links":{"self":{"href":"/owners/o-1"}},"id":"o-1"}}}"""));

        var template = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });

        var owner = template.Owner!.Value!;
        owner.Links.Should().BeEmpty();
        owner.UpstreamLinkEvidence.Should().BeNull();
        EvidenceOf(template).Rels.Should().BeEquivalentTo("self", "archive");
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Created_or_accepted_content_its_host_linked_records_its_rels(HttpStatusCode status)
    {
        await using var provider = CreateProvider(_ => Json(
            status,
            """{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}"""));
        var transport = BlueprintClientTransport.Create<SampleContractApi>(provider);

        var plain = await transport.ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });
        var wrapped = status == HttpStatusCode.Created
            ? (await transport.ForwardAsync<GetTemplateQuery, Results<CreatedResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(new GetTemplateQuery { Id = "t-1" })).AsT1.Content
            : (await transport.ForwardAsync<GetTemplateQuery, Results<AcceptedResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(new GetTemplateQuery { Id = "t-1" })).AsT1.Content;

        // "archive" is hidden: the host that wrote "self" checked its links.
        EvidenceOf(plain).Rels.Should().Equal("self");
        EvidenceOf(wrapped).Rels.Should().Equal("self");
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task Created_or_accepted_content_with_no_links_records_nothing_as_an_older_host_never_checked_any(HttpStatusCode status)
    {
        // A host on a Blueprint before #262 wrote a CreatedResult's and an AcceptedResult's content with "$links":{} whatever
        // its link checkers would have said, so an empty $links there is no evidence that a link was hidden.
        await using var provider = CreateProvider(_ => Json(
            status,
            """[{"$links":{"self":{"href":"/t-1"}},"id":"t-1"},{"$links":{},"id":"t-2"},{"id":"t-3"}]"""));

        var items = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, TemplateApiResource[]>(new GetTemplateQuery { Id = "t-1" });

        EvidenceOf(items[0]).Rels.Should().Equal("self");
        items[1].UpstreamLinkEvidence.Should().BeNull();
        items[2].UpstreamLinkEvidence.Should().BeNull();
    }

    [Fact]
    public async Task Not_found_content_records_nothing_as_its_host_never_links_it()
    {
        await using var provider = CreateProvider(static _ => Json(
            HttpStatusCode.NotFound,
            """{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}"""));

        var missing = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(new GetTemplateQuery { Id = "t-1" });

        missing.AsT2.Content.UpstreamLinkEvidence.Should().BeNull();
    }

    [Fact]
    public async Task A_paged_list_read_by_a_typed_client_records_the_lists_own_rels_and_each_items()
    {
        const string PageJson = """
            {"$links":{"next":{"href":"/templates/paged?page=2"}},
             "values":[
               {"$links":{"self":{"href":"/t-1"},"archive":{"href":"/t-1/archive"}},"id":"t-1"},
               {"$links":{"self":{"href":"/t-2"}},"id":"t-2"},
               {"id":"t-3"}],
             "total":3,"pageSize":3,"currentPage":1}
            """;
        await using var provider = CreateProvider(static _ => Json(HttpStatusCode.OK, PageJson));

        var page = await provider.GetRequiredService<ISampleContractApi>().GetPagedTemplatesAsync(new GetPagedTemplatesQuery());

        EvidenceOf(page).Rels.Should().Equal("next");
        page.Links.Should().BeEmpty();

        var items = page.Values.ToArray();
        items.Select(static t => EvidenceOf(t).Client).Should().AllBeEquivalentTo(typeof(SampleContractApi));
        EvidenceOf(items[0]).Rels.Should().BeEquivalentTo("self", "archive");
        EvidenceOf(items[1]).Rels.Should().Equal("self");
        EvidenceOf(items[2]).Rels.Should().BeEmpty("an item the upstream wrote no $links for is evidence that it wrote none");
        items.Should().AllSatisfy(static t => t.Links.Should().BeEmpty());
    }

    [Theory]
    [InlineData("""{"$links":{},"id":"t-1"}""")]
    [InlineData("""{"id":"t-1"}""")]
    [InlineData("""{"$links":null,"id":"t-1"}""")]
    public async Task A_resource_the_upstream_wrote_no_links_on_is_recorded_as_read_with_none(string json)
    {
        await using var provider = CreateProvider(_ => Json(HttpStatusCode.OK, json));

        var template = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });

        // The client read it, and the upstream would have hidden any link it wrote none of.
        var evidence = EvidenceOf(template);
        evidence.Client.Should().Be(typeof(SampleContractApi));
        evidence.Rels.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_client_over_the_same_options_records_itself_as_the_reader()
    {
        // Both transports are made over the container's one options instance, so a record kept by options alone would name
        // whichever client was made first.
        await using var provider = CreateProvider(static _ => Json(HttpStatusCode.OK, """[{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}]"""));

        var local = await provider.GetRequiredService<ILocalOperationsApi>().FindTemplateCopiesAsync(new FindTemplateCopiesQuery { Id = "t-1" });
        var sample = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplatesQuery, TemplateApiResource[]>(new GetTemplatesQuery());
        var localForward = await BlueprintClientTransport.Create<LocalOperationsApi>(provider)
            .ForwardAsync<FindTemplateCopiesQuery, TemplateApiResource[]>(new FindTemplateCopiesQuery { Id = "t-1" });

        EvidenceOf(local.Should().ContainSingle().Which).Client.Should().Be(typeof(LocalOperationsApi));
        EvidenceOf(sample.Should().ContainSingle().Which).Client.Should().Be(typeof(SampleContractApi));
        EvidenceOf(localForward.Should().ContainSingle().Which).Client.Should().Be(typeof(LocalOperationsApi));
    }

    [Fact]
    public async Task A_client_declaring_a_serializer_context_still_records_the_resources_it_reads()
    {
        // The context is applied to the transport after it is made for the client, which must not lose the client.
        await using var provider = CreateProvider(static _ => Json(HttpStatusCode.OK, """{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}"""));

        var template = await BlueprintClientTransport.Create<PricingApi>(provider)
            .ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });

        EvidenceOf(template).Client.Should().Be(typeof(PricingApi));
        EvidenceOf(template).Rels.Should().Equal("self");
    }

    [Fact]
    public async Task A_resource_events_data_records_the_rels_the_upstream_wrote_on_it()
    {
        await using var provider = CreateProvider(static _ => Json(
            HttpStatusCode.Created,
            """{"$object":"event","eventId":"templateCreated","changeType":"Created","resourceObject":"template","resourceId":"t-1","data":{"$links":{"self":{"href":"/t-1"},"archive":{"href":"/t-1/archive"}},"id":"t-1"}}"""));

        var created = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<CreateTemplateCommand, ResourceEventResult<TemplateApiResource>>(new CreateTemplateCommand { Name = "n", HtmlSource = "h", PlainTextSource = "p" });

        EvidenceOf(created.Content).Rels.Should().BeEquivalentTo("self", "archive");
        created.Content.Links.Should().BeEmpty();
    }

    [Fact]
    public async Task A_transport_no_client_made_records_nothing()
    {
        var transport = new BlueprintHttpClient(new System.Net.Http.HttpClient(new FakeHttpHandler(static _ => Json(
            HttpStatusCode.OK,
            """{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}""")))
        {
            BaseAddress = _baseAddress,
        });

        var template = await transport.ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });

        template.UpstreamLinkEvidence.Should().BeNull("no client is known to have read it, so nothing can be gated on it");
    }

    [Fact]
    public async Task The_containers_options_a_host_reads_bodies_with_record_nothing_and_still_never_read_links()
    {
        // A gateway's host and its clients share the container's options. A request body the host reads with them must carry
        // no evidence, and their metadata, which the host's OpenAPI document is described from, must be unchanged.
        await using var provider = CreateProvider(static _ => Json(HttpStatusCode.OK, """{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}"""));

        _ = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });

        var containerOptions = provider.GetRequiredService<IOptions<BlueprintJsonOptions>>().Value.SerializerOptions;
        var body = JsonSerializer.Deserialize<TemplateApiResource>("""{"$links":{"self":{"href":"/t-1"}},"id":"t-1"}""", containerOptions)!;

        body.UpstreamLinkEvidence.Should().BeNull();
        body.Links.Should().BeEmpty();
        containerOptions.GetTypeInfo(typeof(TemplateApiResource)).Properties.Single(static p => p.Name == "$links").Set.Should().BeNull();
    }

    [Fact]
    public async Task Links_written_in_a_shape_the_client_does_not_read_are_still_recorded_by_rel_without_failing_the_read()
    {
        // Only the rels are read: a link with no camel-cased href, or no object at all, is not this client's to validate.
        await using var provider = CreateProvider(static _ => Json(
            HttpStatusCode.OK,
            """{"$links":{"self":{"Href":"/t-1"},"archive":"/t-1/archive","publish":{"href":null}},"id":"t-1"}"""));

        var template = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, TemplateApiResource>(new GetTemplateQuery { Id = "t-1" });

        EvidenceOf(template).Rels.Should().BeEquivalentTo("self", "archive", "publish");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task A_response_larger_than_the_read_buffer_records_each_items_own_rels(int? bufferSize)
    {
        // A body read in more than one buffer reaches the converter with a reader that is not on its final block, where
        // Utf8JsonReader.Skip throws: a forward of a long list once failed as a 500 for it. A buffer of one byte puts every
        // $links across a boundary.
        const int Count = 400;
        var json = "[" + string.Join(",", Enumerable.Range(0, Count).Select(static i => i % 2 == 0
            ? $$$"""{"$links":{"self":{"href":"https://inner.internal/api/templates/t-{{{i}}}","type":"template"},"archive":{"href":"https://inner.internal/api/templates/t-{{{i}}}/archive","type":"template"}},"id":"t-{{{i}}}","name":"Template {{{i}}}"}"""
            : $$$"""{"$links":{"self":{"href":"https://inner.internal/api/templates/t-{{{i}}}","type":"template"}},"id":"t-{{{i}}}","name":"Template {{{i}}}"}""")) + "]";
        json.Length.Should().BeGreaterThan(new JsonSerializerOptions().DefaultBufferSize, "the body must not fit one default buffer");

        await using var provider = CreateProvider(
            _ => Json(HttpStatusCode.OK, json),
            bufferSize is { } size ? options => options.DefaultBufferSize = size : null);

        var templates = await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplatesQuery, TemplateApiResource[]>(new GetTemplatesQuery());

        templates.Should().HaveCount(Count);
        templates.Where(static t => int.Parse(t.Id[2..], System.Globalization.CultureInfo.InvariantCulture) % 2 == 0)
            .Should().HaveCount(Count / 2).And.AllSatisfy(static t => EvidenceOf(t).Rels.Should().BeEquivalentTo("self", "archive"));
        templates.Where(static t => int.Parse(t.Id[2..], System.Globalization.CultureInfo.InvariantCulture) % 2 == 1)
            .Should().HaveCount(Count / 2).And.AllSatisfy(static t => EvidenceOf(t).Rels.Should().Equal("self"));
        templates.Should().AllSatisfy(static t => t.Links.Should().BeEmpty());
    }

    [Fact]
    public async Task A_resource_written_with_a_clients_options_is_written_as_with_the_containers()
    {
        // A client's options write what it sends, and Blueprint.Testing's client stub writes its canned results with them.
        await using var provider = CreateProvider(static _ => Json(HttpStatusCode.OK, "{}"));
        var resource = new TemplateApiResource("t-1", "Linked", "<p>x</p>", "x");
        resource.AddLink("self", new Link { Href = "/templates/t-1", Type = "template" });
        resource.AddLink("archive", new Link { Href = "/templates/t-1/archive" });

        var clientOptions = BlueprintClientTransport.Create<SampleContractApi>(provider).JsonOptions;
        var containerOptions = provider.GetRequiredService<IOptions<BlueprintJsonOptions>>().Value.SerializerOptions;

        var written = JsonSerializer.Serialize(resource, clientOptions);

        written.Should().Be(JsonSerializer.Serialize(resource, containerOptions));
        written.Should().Contain(""""$links":{"self":{"href":"/templates/t-1","type":"template"},"archive":{"href":"/templates/t-1/archive","type":null}}"""");
    }

    private static UpstreamLinkEvidence EvidenceOf(ApiResource resource)
    {
        resource.UpstreamLinkEvidence.Should().NotBeNull("a Blueprint client's transport read this {0}", resource.GetType().Name);

        return resource.UpstreamLinkEvidence!;
    }

    private static ServiceProvider CreateProvider(Func<HttpRequestMessage, HttpResponseMessage> respond, Action<JsonSerializerOptions>? configureJson = null)
    {
        var services = new ServiceCollection();

        if (configureJson is not null)
        {
            services.AddOptions<BlueprintJsonOptions>().Configure(options => configureJson(options.SerializerOptions));
        }

        services.AddBlueprintClient<ISampleContractApi, SampleContractApi>(static (_, client) => client.BaseAddress = _baseAddress)
            .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpHandler(respond));
        services.AddBlueprintClient<ILocalOperationsApi, LocalOperationsApi>(static (_, client) => client.BaseAddress = _baseAddress)
            .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpHandler(respond));
        services.AddBlueprintClient<PricingApi, PricingApi>(static (_, client) => client.BaseAddress = _baseAddress)
            .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpHandler(respond));

        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
