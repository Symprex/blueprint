using System.Text;
using AwesomeAssertions;
using Blueprint.Model;
using Blueprint.Runtime.Artifacts;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Artifacts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Blueprint.SourceGenerator.Tests.Artifacts;

public class ManifestInspectionEndpointTests
{
    private const string ResourceName = "Blueprint.SourceGenerator.Tests.Artifacts.ManifestResources.operations.manifest.json";
    private const string MarkdownResourceName = "Blueprint.SourceGenerator.Tests.Artifacts.ManifestResources.operations.manifest.md";
    private const string SchemaResourceName = "Blueprint.SourceGenerator.Tests.Artifacts.ManifestResources.GeneratedManifestEnvelope.schema.json";
    private const string SnapshotsFolder = "ManifestSnapshots/";

    [Fact]
    public async Task When_mapped_in_development_then_manifest_json_endpoint_returns_embedded_manifest_and_production_stays_dark()
    {
        var developmentEndpoints = CreateEndpoints(Environments.Development);
        developmentEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        var jsonEndpoint = FindEndpoint(developmentEndpoints, "api/.blueprint/manifests/operations.json");

        jsonEndpoint.Should().NotBeNull();

        var response = await InvokeEndpointAsync(jsonEndpoint!);
        var expectedJson = ManifestResourceLoader.LoadRequiredString(typeof(ManifestInspectionEndpointTests).Assembly, ResourceName);

        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.ContentType.Should().Be("application/json; charset=utf-8");
        response.Body.Should().Be(expectedJson);

        var productionEndpoints = CreateEndpoints(Environments.Production);
        productionEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        FindEndpoint(productionEndpoints, "api/.blueprint/manifests/operations.json").Should().BeNull();
    }

    [Fact]
    public async Task When_mapped_in_development_then_manifest_markdown_endpoint_returns_embedded_markdown_and_production_stays_dark()
    {
        var developmentEndpoints = CreateEndpoints(Environments.Development);
        developmentEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        var markdownEndpoint = FindEndpoint(developmentEndpoints, "api/.blueprint/manifests/operations.md");

        markdownEndpoint.Should().NotBeNull();

        var response = await InvokeEndpointAsync(markdownEndpoint!);
        var expectedMarkdown = ManifestResourceLoader.LoadRequiredString(typeof(ManifestInspectionEndpointTests).Assembly, MarkdownResourceName);

        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.ContentType.Should().Be("text/markdown; charset=utf-8");
        response.Body.Should().Be(expectedMarkdown);

        var productionEndpoints = CreateEndpoints(Environments.Production);
        productionEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        FindEndpoint(productionEndpoints, "api/.blueprint/manifests/operations.md").Should().BeNull();
    }

    [Fact]
    public async Task When_mapped_in_development_then_manifest_schema_endpoint_returns_embedded_schema_and_production_stays_dark()
    {
        var developmentEndpoints = CreateEndpoints(Environments.Development);
        developmentEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        var schemaEndpoint = FindEndpoint(developmentEndpoints, "api/.blueprint/manifests/operations.schema.json");

        schemaEndpoint.Should().NotBeNull();

        var response = await InvokeEndpointAsync(schemaEndpoint!);
        var expectedSchema = ManifestResourceLoader.LoadRequiredString(typeof(ManifestInspectionEndpointTests).Assembly, SchemaResourceName);

        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.ContentType.Should().Be("application/schema+json; charset=utf-8");
        response.Body.Should().Be(expectedSchema);

        var productionEndpoints = CreateEndpoints(Environments.Production);
        productionEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        FindEndpoint(productionEndpoints, "api/.blueprint/manifests/operations.schema.json").Should().BeNull();
    }

    [Fact]
    public void When_hosted_markdown_fixture_loaded_then_it_matches_manifest_json_projection()
    {
        var manifestJson = ManifestResourceLoader.LoadRequiredString(typeof(ManifestInspectionEndpointTests).Assembly, ResourceName);
        var markdown = ManifestResourceLoader.LoadRequiredString(typeof(ManifestInspectionEndpointTests).Assembly, MarkdownResourceName);

        GeneratedManifestEnvelope.FromJson(manifestJson).ToMarkdown()
            .Should()
            .Be(markdown.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_mapped_in_development_then_manifest_diagnostics_page_returns_html_shell_and_production_stays_dark()
    {
        var developmentEndpoints = CreateEndpoints(Environments.Development);
        developmentEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        var htmlEndpoint = FindEndpoint(developmentEndpoints, "api/.blueprint/manifests/operations.html");

        htmlEndpoint.Should().NotBeNull();

        var response = await InvokeEndpointAsync(htmlEndpoint!);

        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.ContentType.Should().Be("text/html; charset=utf-8");

        await Verify(response.Body)
            .UseDirectory(SnapshotsFolder);

        var productionEndpoints = CreateEndpoints(Environments.Production);
        productionEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        FindEndpoint(productionEndpoints, "api/.blueprint/manifests/operations.html").Should().BeNull();
    }

    [Fact]
    public async Task When_mapped_in_development_then_manifest_diagnostics_page_renders_enriched_per_operation_manifest_columns()
    {
        var developmentEndpoints = CreateEndpoints(Environments.Development);
        developmentEndpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        var htmlEndpoint = FindEndpoint(developmentEndpoints, "api/.blueprint/manifests/operations.html");
        var response = await InvokeEndpointAsync(htmlEndpoint!);

        // The enriched page should render columns for the key manifest module entries
        response.Body.Should().Contain("HTTP", "page should have an HTTP method column header");
        response.Body.Should().Contain("Auth", "page should have an Auth column header");
        response.Body.Should().Contain("Validation", "page should have a Validation column header");
        response.Body.Should().Contain("Result", "page should have a Result column header");

        // The JavaScript should read the per-operation manifest keys from the modules
        response.Body.Should().Contain("httpRouting", "page JS should read httpRouting manifest entries");
        response.Body.Should().Contain("authorization", "page JS should read authorization manifest entries");
        response.Body.Should().Contain("validation", "page JS should read validation manifest entries");
        response.Body.Should().Contain("resultContract", "page JS should read resultContract manifest entries");
    }

    [Fact]
    public async Task When_mapped_in_development_then_manifest_diagnostics_page_avoids_echoing_raw_fetch_errors()
    {
        var endpoints = CreateEndpoints(Environments.Development);
        endpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        var htmlEndpoint = FindEndpoint(endpoints, "api/.blueprint/manifests/operations.html");

        htmlEndpoint.Should().NotBeNull();

        var response = await InvokeEndpointAsync(htmlEndpoint!);

        response.Body.Should().Contain("Check browser console for details.");
        response.Body.Should().Contain("console.error(\"Manifest load error:\", error);");
        response.Body.Should().NotContain("Unable to load canonical manifest: ${error.message ?? error}");
    }

    [Fact]
    public void When_manifest_resource_name_is_invalid_then_mapping_fails_fast()
    {
        var endpoints = CreateEndpoints(Environments.Development, "missing.manifest.json");

        var act = () => endpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*missing.manifest.json*");
    }

    [Fact]
    public void When_manifest_schema_resource_name_is_invalid_then_mapping_fails_fast()
    {
        var endpoints = CreateEndpoints(Environments.Development, schemaResourceName: "missing.schema.json");

        var act = () => endpoints.MapBlueprintApi<ManifestInspectionBlueprintApp, BlueprintAppExecutor>("api/");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*missing.schema.json*");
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

    private static TestEndpointRouteBuilder CreateEndpoints(
        string environmentName,
        string resourceName = ResourceName,
        string markdownResourceName = MarkdownResourceName,
        string schemaResourceName = SchemaResourceName)
    {
        var httpOptions = new BlueprintHttpOptions
        {
            OperationsManifestResourceName = resourceName,
            OperationsManifestMarkdownResourceName = markdownResourceName,
            OperationsManifestSchemaResourceName = schemaResourceName,
        };

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment(environmentName))
            .AddSingleton<IOptions<BlueprintHttpOptions>>(Options.Create(httpOptions))
            .AddSingleton(new ManifestInspectionBlueprintApp())
            .AddSingleton<BlueprintAppExecutor>(sp => new BlueprintAppExecutor(sp.GetRequiredService<ManifestInspectionBlueprintApp>()))
            .BuildServiceProvider();

        return new TestEndpointRouteBuilder(services);
    }

    private sealed class ManifestInspectionBlueprintApp : BlueprintApp
    {
        public ManifestInspectionBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(TestOperation), "TestOperation", "ManifestInspectionEndpointTests");
            descriptor.AddUrl(new ApiOperationUrl("/test-operation"));
            this.Register(descriptor);
        }
    }

    private sealed class TestOperation;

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

        public string ApplicationName { get; set; } = typeof(ManifestInspectionEndpointTests).Assembly.GetName().Name ?? "Blueprint.SourceGenerator.Tests";

        public string WebRootPath { get; set; } = string.Empty;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record TestEndpointInvocationResult(
        int StatusCode,
        string? ContentType,
        string Body);
}
