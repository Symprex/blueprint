using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Issue #251: with <see cref="BlueprintHttpOptions.ExposeOperationContext"/> on, the host sets each HTTP request's root
/// operation context in the request's features, where a client's handler finds the key to send on; off, as by default, the
/// features are left as they were.
/// </summary>
public sealed class OperationContextFeatureWireTests
{
    [Fact]
    public async Task The_context_serving_the_request_is_in_its_features_when_exposed()
    {
        var seen = await ServeAsync(expose: true);

        seen.Should().NotBeNull();
        seen!.Descriptor.OperationType.Should().Be<GetErrorContentTypeQuery>();
        seen.IsNested.Should().BeFalse();
    }

    [Fact]
    public async Task The_features_are_left_as_they_were_by_default()
    {
        var seen = await ServeAsync(expose: false);

        seen.Should().BeNull();
    }

    private static async Task<ApiOperationContext?> ServeAsync(bool expose)
    {
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        if (expose)
        {
            builder.Services.Configure<BlueprintHttpOptions>(static options => options.ExposeOperationContext = true);
        }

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
