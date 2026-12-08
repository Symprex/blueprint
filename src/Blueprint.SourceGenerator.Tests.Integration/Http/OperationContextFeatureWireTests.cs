using AwesomeAssertions;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Issue #251: the host sets each HTTP request's root operation context in the request's features, where code serving the
/// request that is not handed the context, such as a client's handler finding the key to send on, finds it.
/// </summary>
public sealed class OperationContextFeatureWireTests
{
    [Fact]
    public async Task The_context_serving_the_request_is_in_its_features()
    {
        var seen = await ServeAsync();

        seen.Should().NotBeNull();
        seen!.Descriptor.OperationType.Should().Be<GetErrorContentTypeQuery>();
        seen.IsNested.Should().BeFalse();
    }

    private static async Task<ApiOperationContext?> ServeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.AddIntegrationTestBlueprintApi(
            static blueprint => blueprint.AddResourceAuthorizationProvider<PermitAllResourceAuthorizationProvider>());

        await using var app = builder.Build();
        ApiOperationContext? seen = null;

        app.Use(async (httpContext, next) =>
        {
            await next(httpContext);
            seen = httpContext.Features.Get<ApiOperationContext>();
        });

        app.MapBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>("api/");

        await app.StartAsync();

        using var client = new System.Net.Http.HttpClient { BaseAddress = new Uri(app.Urls.First().TrimEnd('/') + "/api/") };
        using var response = await client.GetAsync("error-content-types/ok?required=x");
        await app.StopAsync();

        return seen;
    }
}
