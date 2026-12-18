using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Blueprint.Model;
using Blueprint.Runtime.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Blueprint.SourceGenerator.Tests.Artifacts;

public class OpenApiDocumentEndpointTests
{
    [Fact]
    public void When_blueprint_api_is_mapped_then_openapi_document_endpoint_is_registered_at_expected_path()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json");

        endpoint.Should().NotBeNull();
    }

    [Fact]
    public void When_blueprint_api_is_mapped_with_trailing_slash_then_openapi_endpoint_path_is_normalised()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>("api");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json");

        endpoint.Should().NotBeNull();
    }

    [Fact]
    public async Task When_openapi_endpoint_is_invoked_then_response_is_200_ok_with_json_content_type()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.ContentType.Should().Be("application/json; charset=utf-8");
    }

    [Fact]
    public async Task When_openapi_endpoint_is_invoked_then_body_is_valid_openapi_3x_json()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        response.Body.Should().NotBeNullOrEmpty();

        var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.GetProperty("openapi").GetString().Should().StartWith("3.");
        doc.RootElement.TryGetProperty("info", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("paths", out _).Should().BeTrue();
    }

    [Fact]
    public void When_blueprint_api_is_mapped_in_production_then_openapi_endpoint_is_still_registered()
    {
        // OpenAPI is a required part of the HTTP host, not a development-only surface.
        var endpoints = CreateEndpoints(Environments.Production);
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json");

        endpoint.Should().NotBeNull();
    }

    [Fact]
    public async Task When_configure_openapi_sets_custom_title_then_info_title_appears_in_rendered_json()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>(
            "api/",
            configureOpenApi: options => options.Title = "My Custom API");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.GetProperty("info").GetProperty("title").GetString().Should().Be("My Custom API");
    }

    [Fact]
    public async Task When_configure_openapi_sets_custom_version_then_info_version_appears_in_rendered_json()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>(
            "api/",
            configureOpenApi: options => options.Version = "2.5.0");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.GetProperty("info").GetProperty("version").GetString().Should().Be("2.5.0");
    }

    [Fact]
    public async Task When_configure_openapi_sets_description_then_info_description_appears_in_rendered_json()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>(
            "api/",
            configureOpenApi: options => options.Description = "A detailed description.");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.GetProperty("info").GetProperty("description").GetString().Should().Be("A detailed description.");
    }

    [Fact]
    public async Task When_configure_openapi_is_not_provided_then_info_uses_default_title_and_version()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiTestBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        var info = doc.RootElement.GetProperty("info");
        info.GetProperty("title").GetString().Should().Be("Blueprint API");
        info.GetProperty("version").GetString().Should().Be("1.0.0");
    }

    [Fact]
    public async Task When_schema_processors_are_configured_then_openapi_endpoint_renders_processed_schema_components()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiSchemaComponentBlueprintApp, BlueprintAppExecutor>(
            "api/",
            configureOpenApiSchemas: options =>
            {
                options.Processors.Add(static processorContext =>
                    processorContext.Component = processorContext.Component with
                    {
                        Type = "number",
                    });

                options.Processors.Add(static processorContext =>
                    processorContext.Component = processorContext.Component with
                    {
                        Type = processorContext.Component.Type?.ToUpperInvariant(),
                    });
            });

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        var schemaKey = nameof(OpenApiSchemaComponentEndpointResponseDto);
        doc.RootElement
            .GetProperty("components")
            .GetProperty("schemas")
            .GetProperty(schemaKey)
            .GetProperty("type")
            .GetString()
            .Should()
            .Be("NUMBER");
    }

    [Fact]
    public async Task When_openapi_response_represents_same_status_body_bearing_resource_event_union_then_rendered_schema_uses_event_id_discriminator()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiResourceEventUnionBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var schema = JsonDocument.Parse(response.Body).RootElement
            .GetProperty("paths")
            .GetProperty("/resource-event-union")
            .GetProperty("get")
            .GetProperty("responses")
            .GetProperty("201")
            .GetProperty("content")
            .GetProperty("application/json")
            .GetProperty("schema");

        schema.GetProperty("discriminator").GetProperty("propertyName").GetString().Should().Be("eventId");
        var oneOf = schema.GetProperty("oneOf");
        oneOf.GetArrayLength().Should().Be(2);
        oneOf[0].GetProperty("required").EnumerateArray().Select(static item => item.GetString()).Should().Equal("eventId", "resourceId", "content");
        oneOf[0].GetProperty("properties").GetProperty("eventId").GetProperty("enum")[0].GetString().Should().Be("events.created");
        oneOf[0].GetProperty("properties").GetProperty("content").GetProperty("$ref").GetString().Should().Be("#/components/schemas/OpenApiCreatedEventPayload");
        oneOf[1].GetProperty("properties").GetProperty("eventId").GetProperty("enum")[0].GetString().Should().Be("events.updated");
        oneOf[1].GetProperty("properties").GetProperty("content").GetProperty("$ref").GetString().Should().Be("#/components/schemas/OpenApiUpdatedEventPayload");
    }

    [Fact]
    public async Task When_openapi_response_represents_a_union_of_legacy_resource_events_then_its_discriminator_is_what_the_host_writes()
    {
        // Not legacy-derived (legacy had no unions); the wire is legacy's. A legacy event's resourceObject is its resource's
        // type name, fixed by the event's type, and its eventId is "{that name}.{sub-id}", the sub-id chosen by the handler
        // at run time (legacy Blueprint.Http/ResourceEvent.cs:38, :59, :258-261; ApiResource.cs:68-76). The host writes the
        // event through the serializer (HttpOperationResultExecutor, `case ResourceEvent`). So the resourceObject, not the
        // resource types' [ResourceEvent] ids, tells the members apart. The second member is a subclass of ResourceUpdated.
        var schema = await GetLegacyUnionResponseSchemaAsync<OpenApiLegacyResourceEventUnionBlueprintApp>("/legacy-resource-event-union");

        schema.GetProperty("discriminator").GetProperty("propertyName").GetString().Should().Be("resourceObject");
        var oneOf = schema.GetProperty("oneOf");
        oneOf.GetArrayLength().Should().Be(2);
        oneOf[0].GetProperty("type").GetString().Should().Be("object");
        oneOf[0].GetProperty("required").EnumerateArray().Select(static item => item.GetString()).Should().Equal("resourceObject", "data");
        oneOf[0].GetProperty("properties").EnumerateObject().Select(static property => property.Name).Should().Equal("resourceObject", "data");
        oneOf[0].GetProperty("properties").GetProperty("resourceObject").GetProperty("type").GetString().Should().Be("string");
        oneOf[0].GetProperty("properties").GetProperty("resourceObject").GetProperty("enum").EnumerateArray().Select(static item => item.GetString()).Should().Equal("openApiLegacyAlpha");
        oneOf[0].GetProperty("properties").GetProperty("data").GetProperty("$ref").GetString().Should().Be("#/components/schemas/OpenApiLegacyAlphaApiResource");
        oneOf[1].GetProperty("properties").GetProperty("resourceObject").GetProperty("enum").EnumerateArray().Select(static item => item.GetString()).Should().Equal("openApiLegacyBeta");
        oneOf[1].GetProperty("properties").GetProperty("data").GetProperty("$ref").GetString().Should().Be("#/components/schemas/OpenApiLegacyBetaApiResource");
    }

    [Fact]
    public async Task When_openapi_response_represents_a_union_of_legacy_resource_events_whose_resources_share_a_type_name_then_it_has_no_discriminator()
    {
        // OpenApiCollideApiResource and OpenApiCollideResource both have the type name "openApiCollide"
        // (legacy ApiResource.cs:68-76), so the host writes the same resourceObject for either and nothing on the wire
        // tells them apart; their distinct [ResourceEvent] ids are not written.
        var schema = await GetLegacyUnionResponseSchemaAsync<OpenApiCollidingResourceEventUnionBlueprintApp>("/colliding-resource-event-union");

        schema.TryGetProperty("discriminator", out _).Should().BeFalse();
    }

    private static async Task<JsonElement> GetLegacyUnionResponseSchemaAsync<TApp>(string path)
        where TApp : BlueprintApp, new()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<TApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        return JsonDocument.Parse(response.Body).RootElement
            .GetProperty("paths")
            .GetProperty(path)
            .GetProperty("get")
            .GetProperty("responses")
            .GetProperty("200")
            .GetProperty("content")
            .GetProperty("application/json")
            .GetProperty("schema")
            .Clone();
    }

    private static async Task<TestEndpointInvocationResult> InvokeEndpointAsync(RouteEndpoint endpoint)
    {
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext
        {
            Response =
            {
                Body = body,
            },
        };

        await endpoint.RequestDelegate!(context);
        body.Position = 0;

        return new TestEndpointInvocationResult(
            context.Response.StatusCode,
            context.Response.ContentType,
            Encoding.UTF8.GetString(body.ToArray()));
    }

    private static RouteEndpoint? FindEndpoint(TestEndpointRouteBuilder endpoints, string routePattern)
    {
        return endpoints.DataSources
            .SelectMany(static dataSource => dataSource.Endpoints)
            .OfType<RouteEndpoint>()
            .SingleOrDefault(endpoint => string.Equals(endpoint.RoutePattern.RawText, routePattern, StringComparison.Ordinal));
    }

    private static TestEndpointRouteBuilder CreateEndpoints(string environmentName = "Development")
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment(environmentName))
            .AddSingleton<IOptions<BlueprintHttpOptions>>(Options.Create(new BlueprintHttpOptions()))
            .AddSingleton(new OpenApiTestBlueprintApp())
            .AddSingleton<BlueprintAppExecutor>(sp => new BlueprintAppExecutor(sp.GetRequiredService<OpenApiTestBlueprintApp>()))
            .BuildServiceProvider();

        return new TestEndpointRouteBuilder(services);
    }

    private sealed class OpenApiTestBlueprintApp : BlueprintApp
    {
        public OpenApiTestBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(TestOperation), "TestOperation", "OpenApiDocumentEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl("/test"));
            this.Register(descriptor);
        }
    }

    private sealed class TestOperation;

    private sealed class OpenApiSchemaComponentBlueprintApp : BlueprintApp
    {
        public OpenApiSchemaComponentBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(TestOperation), "TestOperation", "OpenApiDocumentEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl("/test"));
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(200, true, ["OkResult"], [typeof(OpenApiSchemaComponentEndpointResponseDto).FullName!]),
            ]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([typeof(OpenApiSchemaComponentEndpointResponseDto).FullName!]));

            this.AppOwnedSerializerContext = new OpenApiSchemaComponentEndpointJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(OpenApiSchemaComponentEndpointJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [typeof(OpenApiSchemaComponentEndpointResponseDto)];
            this.AppOwnedSerializerContextBodyTypeNames = [typeof(OpenApiSchemaComponentEndpointResponseDto).FullName!];
            this.Register(descriptor);
        }
    }

    private sealed class OpenApiResourceEventUnionBlueprintApp : BlueprintApp
    {
        public OpenApiResourceEventUnionBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(ResourceEventUnionOperation), "ResourceEventUnionOperation", "OpenApiDocumentEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl("/resource-event-union"));
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationHttpMethodMetadataFeatureData(["GET"]));
            descriptor.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(
                    201,
                    true,
                    [
                        "Blueprint.Runtime.Exec.ResourceEventResult<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiCreatedEventPayload>",
                        "Blueprint.Runtime.Exec.ResourceEventResult<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiUpdatedEventPayload>",
                    ],
                    [
                        typeof(OpenApiCreatedEventPayload).FullName!,
                        typeof(OpenApiUpdatedEventPayload).FullName!,
                    ]),
            ]));
            descriptor.SetFeatureData(new OperationResourceEventMetadataFeatureData([
                new OperationResourceEventMetadata(
                    "Blueprint.Runtime.Exec.ResourceEventResult<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiCreatedEventPayload>",
                    typeof(OpenApiCreatedEventPayload).FullName!,
                    "events.created"),
                new OperationResourceEventMetadata(
                    "Blueprint.Runtime.Exec.ResourceEventResult<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiUpdatedEventPayload>",
                    typeof(OpenApiUpdatedEventPayload).FullName!,
                    "events.updated"),
            ]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([
                typeof(OpenApiCreatedEventPayload).FullName!,
                typeof(OpenApiUpdatedEventPayload).FullName!,
            ]));

            this.AppOwnedSerializerContext = new OpenApiResourceEventUnionJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(OpenApiResourceEventUnionJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [typeof(OpenApiCreatedEventPayload), typeof(OpenApiUpdatedEventPayload)];
            this.AppOwnedSerializerContextBodyTypeNames = [typeof(OpenApiCreatedEventPayload).FullName!, typeof(OpenApiUpdatedEventPayload).FullName!];
            this.Register(descriptor);
        }
    }

    // The names are the ones the generator gives (Roslyn's display names; HttpResponseMetadataModule,
    // ResourceEventMetadataModule), a nested subclass's with a dot. The ids stand for the resources' [ResourceEvent] ids.
    private sealed class OpenApiLegacyResourceEventUnionBlueprintApp() : LegacyResourceEventUnionBlueprintApp(
        typeof(LegacyResourceEventUnionOperation),
        "/legacy-resource-event-union",
        ("Blueprint.Http.ResourceCreated<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiLegacyAlphaApiResource>", typeof(OpenApiLegacyAlphaApiResource), "alpha.created"),
        ("Blueprint.SourceGenerator.Tests.Artifacts.OpenApiDocumentEndpointTests.OpenApiLegacyBetaUpdated", typeof(OpenApiLegacyBetaApiResource), "beta.updated"));

    private sealed class OpenApiCollidingResourceEventUnionBlueprintApp() : LegacyResourceEventUnionBlueprintApp(
        typeof(CollidingResourceEventUnionOperation),
        "/colliding-resource-event-union",
        ("Blueprint.Http.ResourceCreated<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiCollideApiResource>", typeof(OpenApiCollideApiResource), "collide.one"),
        ("Blueprint.Http.ResourceUpdated<Blueprint.SourceGenerator.Tests.Artifacts.OpenApiCollideResource>", typeof(OpenApiCollideResource), "collide.two"));

    private abstract class LegacyResourceEventUnionBlueprintApp : BlueprintApp
    {
        protected LegacyResourceEventUnionBlueprintApp(
            Type operationType,
            string url,
            (string ResultTypeName, Type ResourceType, string EventId) first,
            (string ResultTypeName, Type ResourceType, string EventId) second)
        {
            var descriptor = new ApiOperationDescriptor(operationType, operationType.Name, "OpenApiDocumentEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl(url));
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationHttpMethodMetadataFeatureData(["GET"]));
            descriptor.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(
                    200,
                    true,
                    [first.ResultTypeName, second.ResultTypeName],
                    [first.ResourceType.FullName!, second.ResourceType.FullName!]),
            ]));
            descriptor.SetFeatureData(new OperationResourceEventMetadataFeatureData([
                new OperationResourceEventMetadata(first.ResultTypeName, first.ResourceType.FullName!, first.EventId),
                new OperationResourceEventMetadata(second.ResultTypeName, second.ResourceType.FullName!, second.EventId),
            ]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([first.ResourceType.FullName!, second.ResourceType.FullName!]));

            this.AppOwnedSerializerContext = new OpenApiLegacyResourceEventUnionJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(OpenApiLegacyResourceEventUnionJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [first.ResourceType, second.ResourceType];
            this.AppOwnedSerializerContextBodyTypeNames = [first.ResourceType.FullName!, second.ResourceType.FullName!];
            this.Register(descriptor);
        }
    }

    // IReturn only: an IOperation would have the generator in this project generate for it.
    private sealed class LegacyResourceEventUnionOperation
        : IReturn<Results<Blueprint.Http.ResourceCreated<OpenApiLegacyAlphaApiResource>, OpenApiLegacyBetaUpdated>>;

    private sealed class OpenApiLegacyBetaUpdated(OpenApiLegacyBetaApiResource data) : Blueprint.Http.ResourceUpdated<OpenApiLegacyBetaApiResource>(data);

    private sealed class CollidingResourceEventUnionOperation
        : IReturn<Results<Blueprint.Http.ResourceCreated<OpenApiCollideApiResource>, Blueprint.Http.ResourceUpdated<OpenApiCollideResource>>>;

    private sealed class TestEndpointRouteBuilder(IServiceProvider serviceProvider) : IEndpointRouteBuilder
    {
        public ICollection<EndpointDataSource> DataSources { get; } = [];

        public IServiceProvider ServiceProvider { get; } = serviceProvider;

        public IApplicationBuilder CreateApplicationBuilder()
        {
            return new ApplicationBuilder(this.ServiceProvider);
        }
    }

    private sealed class TestWebHostEnvironment(string environmentName) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Blueprint.SourceGenerator.Tests";

        public string WebRootPath { get; set; } = string.Empty;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record TestEndpointInvocationResult(
        int StatusCode,
        string? ContentType,
        string Body);

    private sealed class ResourceEventUnionOperation;

    [Fact]
    public async Task When_schema_body_type_is_generic_then_schema_key_uses_of_convention()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiGenericSchemaNameBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        var schemas = doc.RootElement.GetProperty("components").GetProperty("schemas");

        // Generic type OpenApiGenericWrapper<GenericSchemaInner> produces schema key "OpenApiGenericWrapperOfGenericSchemaInner".
        schemas.TryGetProperty("OpenApiGenericWrapperOfGenericSchemaInner", out var wrapperSchema).Should()
            .BeTrue("generic schema key should use the 'Of' convention");

        wrapperSchema.GetProperty("title").GetString().Should().Be("OpenApiGenericWrapperOfGenericSchemaInner");
        wrapperSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task When_linked_resource_is_a_closed_generic_then_its_schema_component_renders_x_links()
    {
        // A closed generic's schema key ("OpenApiGenericWrapperOfGenericSchemaInner") differs from its CLR Name
        // ("OpenApiGenericWrapper`1"), unlike a non-generic's, so only a lookup through the projection's key finds it.
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiLinkedGenericResourceBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        var wrapperSchema = doc.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("OpenApiGenericWrapperOfGenericSchemaInner");

        wrapperSchema.TryGetProperty("x-links", out var links).Should().BeTrue(
            "the closed generic resource is the target of a non-self link");
        links.EnumerateArray()
            .Select(static link => (
                Rel: link.GetProperty("rel").GetString(),
                OperationId: link.GetProperty("operationId").GetString(),
                Method: link.GetProperty("method").GetString()))
            .Should()
            .Equal(("archive", "ArchiveGenericWrapper", "POST"));
    }

    [Fact]
    public async Task When_schema_body_type_has_multiple_generic_arguments_then_schema_key_uses_of_and_and_convention()
    {
        var endpoints = CreateEndpoints();
        endpoints.MapBlueprintApi<OpenApiMultiGenericSchemaNameBlueprintApp, BlueprintAppExecutor>("api/");

        var endpoint = FindEndpoint(endpoints, "api/.blueprint/openapi.json")!;
        var response = await InvokeEndpointAsync(endpoint);

        var doc = JsonDocument.Parse(response.Body);
        var schemas = doc.RootElement.GetProperty("components").GetProperty("schemas");

        // Multi-arg generic produces "OpenApiGenericPairOfGenericSchemaAlphaAndGenericSchemaBeta".
        schemas.TryGetProperty("OpenApiGenericPairOfGenericSchemaAlphaAndGenericSchemaBeta", out _).Should()
            .BeTrue("multi-arg generic schema key should use 'Of...And...' convention");
    }

    private sealed class OpenApiGenericSchemaNameBlueprintApp : BlueprintApp
    {
        public OpenApiGenericSchemaNameBlueprintApp()
        {
            // Use the real generic type so the serializer context and schema projection pipeline
            // can resolve it. The body type name uses angle-bracket format matching what the
            // source generator produces via ToDisplayString(FullyQualifiedFormat).
            var genericType = typeof(OpenApiGenericWrapper<GenericSchemaInner>);
            var bodyTypeName = $"Blueprint.SourceGenerator.Tests.Artifacts.OpenApiGenericWrapper<Blueprint.SourceGenerator.Tests.Artifacts.GenericSchemaInner>";

            var descriptor = new ApiOperationDescriptor(typeof(TestOperation), "TestOperation", "OpenApiDocumentEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl("/test"));
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(200, true, ["OkResult"], [bodyTypeName]),
            ]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([bodyTypeName]));

            this.AppOwnedSerializerContext = new OpenApiGenericSchemaJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(OpenApiGenericSchemaJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [genericType];
            this.AppOwnedSerializerContextBodyTypeNames = [bodyTypeName];
            this.Register(descriptor);
        }
    }

    private sealed class ArchiveGenericWrapperOperation;

    /// <summary>
    /// Covers the closed generic <see cref="OpenApiGenericWrapper{T}"/> as a response body, and makes it the target of a
    /// non-self <c>archive</c> link from a POST operation, as a legacy consumer's <c>TenantListOfPlan</c> is in its legacy spec.
    /// </summary>
    private sealed class OpenApiLinkedGenericResourceBlueprintApp : BlueprintApp
    {
        public OpenApiLinkedGenericResourceBlueprintApp()
        {
            var genericType = typeof(OpenApiGenericWrapper<GenericSchemaInner>);
            var bodyTypeName = $"Blueprint.SourceGenerator.Tests.Artifacts.OpenApiGenericWrapper<Blueprint.SourceGenerator.Tests.Artifacts.GenericSchemaInner>";

            var query = new ApiOperationDescriptor(typeof(TestOperation), "TestOperation", "OpenApiDocumentEndpointTests");
            query.AddUrl(new ApiOperationUrl("/test"));
            query.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            query.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(200, true, ["OkResult"], [bodyTypeName]),
            ]));
            query.SetFeatureData(new OperationSerializerContextCoverageFeatureData([bodyTypeName]));

            var archive = new ApiOperationDescriptor(typeof(ArchiveGenericWrapperOperation), "ArchiveGenericWrapper", "OpenApiDocumentEndpointTests");
            archive.AddUrl(new ApiOperationUrl("/test/archive"));
            archive.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            archive.SetFeatureData(WellKnownFeatureData.HttpPost);
            archive.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(204, false, ["NoContentResult"], []),
            ]));
            archive.SetFeatureData(new OperationSerializerContextCoverageFeatureData([]));
            archive.AddLink(new ApiOperationLink(archive, "/test/archive", "/test/archive", "archive", genericType));

            this.AppOwnedSerializerContext = new OpenApiGenericSchemaJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(OpenApiGenericSchemaJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [genericType];
            this.AppOwnedSerializerContextBodyTypeNames = [bodyTypeName];
            this.Register(query);
            this.Register(archive);
        }
    }

    private sealed class OpenApiMultiGenericSchemaNameBlueprintApp : BlueprintApp
    {
        public OpenApiMultiGenericSchemaNameBlueprintApp()
        {
            var genericType = typeof(OpenApiGenericPair<GenericSchemaAlpha, GenericSchemaBeta>);
            var bodyTypeName = $"Blueprint.SourceGenerator.Tests.Artifacts.OpenApiGenericPair<Blueprint.SourceGenerator.Tests.Artifacts.GenericSchemaAlpha, Blueprint.SourceGenerator.Tests.Artifacts.GenericSchemaBeta>";

            var descriptor = new ApiOperationDescriptor(typeof(TestOperation), "TestOperation", "OpenApiDocumentEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl("/test"));
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationHttpResponseMetadataFeatureData([
                new OperationHttpResponseMetadata(200, true, ["OkResult"], [bodyTypeName]),
            ]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([bodyTypeName]));

            this.AppOwnedSerializerContext = new OpenApiMultiGenericSchemaJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(OpenApiMultiGenericSchemaJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [genericType];
            this.AppOwnedSerializerContextBodyTypeNames = [bodyTypeName];
            this.Register(descriptor);
        }
    }
}

public sealed class OpenApiSchemaComponentEndpointResponseDto
{
    public string? Name { get; init; }
}

[JsonSerializable(typeof(OpenApiSchemaComponentEndpointResponseDto))]
public partial class OpenApiSchemaComponentEndpointJsonContext : JsonSerializerContext;

public sealed class OpenApiCreatedEventPayload
{
    public string? DisplayName { get; init; }
}

public sealed class OpenApiUpdatedEventPayload
{
    public int Version { get; init; }
}

[JsonSerializable(typeof(OpenApiCreatedEventPayload))]
[JsonSerializable(typeof(OpenApiUpdatedEventPayload))]
public partial class OpenApiResourceEventUnionJsonContext : JsonSerializerContext;

public sealed partial class OpenApiLegacyAlphaApiResource : ApiResource
{
    public string? Name { get; init; }
}

public sealed partial class OpenApiLegacyBetaApiResource : ApiResource
{
    public int Version { get; init; }
}

public sealed partial class OpenApiCollideApiResource : ApiResource
{
    public string? Name { get; init; }
}

public sealed partial class OpenApiCollideResource : ApiResource
{
    public int Version { get; init; }
}

[JsonSerializable(typeof(OpenApiLegacyAlphaApiResource))]
[JsonSerializable(typeof(OpenApiLegacyBetaApiResource))]
[JsonSerializable(typeof(OpenApiCollideApiResource))]
[JsonSerializable(typeof(OpenApiCollideResource))]
public partial class OpenApiLegacyResourceEventUnionJsonContext : JsonSerializerContext;

public sealed class GenericSchemaInner
{
    public string? Value { get; init; }
}

public sealed class OpenApiGenericWrapper<T>
{
    public T? Data { get; init; }

    public string? Tag { get; init; }
}

[JsonSerializable(typeof(OpenApiGenericWrapper<GenericSchemaInner>))]
public partial class OpenApiGenericSchemaJsonContext : JsonSerializerContext;

public sealed class GenericSchemaAlpha
{
    public string? Name { get; init; }
}

public sealed class GenericSchemaBeta
{
    public int Count { get; init; }
}

public sealed class OpenApiGenericPair<T1, T2>
{
    public T1? First { get; init; }

    public T2? Second { get; init; }
}

[JsonSerializable(typeof(OpenApiGenericPair<GenericSchemaAlpha, GenericSchemaBeta>))]
public partial class OpenApiMultiGenericSchemaJsonContext : JsonSerializerContext;
