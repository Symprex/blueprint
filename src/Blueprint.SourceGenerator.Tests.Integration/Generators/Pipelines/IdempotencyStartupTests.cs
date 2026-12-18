using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Idempotency;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #203: an app with an operation that opted in to idempotency with an <c>[IdempotencyKey]</c> property refuses to
/// start when no <see cref="IIdempotencyStore"/> is registered, listing the operations, and its first call says the same
/// where the check was not run (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, D3).
/// </summary>
public class IdempotencyStartupTests
{
    [Fact]
    public async Task A_host_started_with_no_store_fails_naming_every_opted_in_operation()
    {
        await using var app = BuildApp(static _ => { });

        var start = () => app.StartAsync();

        var failure = (await start.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Message.Should().Contain("CreateIdempotentWidget");
        failure.Message.Should().Contain("CreateIdempotentCreatedWidget");

        // Signature365 #8054: a forwarded key and an [Expose] gateway over an opted-in operation store nothing, so need no store.
        failure.Message.Should().NotContain("ForwardedIdempotentWidget").And.NotContain("ExposedIdempotentTemplateExport");
        failure.Message.Should().Contain("AddMartenIdempotencyStore");
        failure.Message.Should().Contain("AddInMemoryIdempotencyStore");
    }

    [Fact]
    public void A_host_with_an_opted_in_app_registered_before_another_app_still_fails_without_a_store()
    {
        // Each AddBlueprintApi registers a BlueprintApp. The check used to resolve only the last, so an opted-in app
        // registered first was missed, and its first idempotent request failed instead of the host refusing to start.
        var services = new ServiceCollection();
        services.AddSingleton<BlueprintApp>(new IntegrationTestBlueprintApp());
        services.AddSingleton<BlueprintApp>(new AppWithoutIdempotentOperations());
        using var provider = services.BuildServiceProvider();

        var verify = () => IdempotencyStoreStartupCheck.Verify(provider);

        verify.Should().Throw<InvalidOperationException>().WithMessage("*CreateIdempotentWidget*");
    }

    [Fact]
    public void RequireIdempotencyKeys_forces_only_the_app_whose_registration_asked_for_it()
    {
        // Two AddBlueprintApi calls in one host: an internal app forces keys, and a public one keeps them optional for the
        // older clients it cannot make upgrade. The setting used to be a container-wide convention, and forced both.
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<AppWithoutIdempotentOperations, IntegrationTestBlueprintAppExecutor>(static builder => builder.RequireIdempotencyKeys());
        services.AddIntegrationTestBlueprintApi();
        using var provider = services.BuildServiceProvider();

        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();

        app.FindOperation(typeof(CreateIdempotentWidgetCommand)).IdempotencyKeyForced.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_started_with_a_store_starts()
    {
        await using var app = BuildApp(static services => services.AddInMemoryIdempotencyStore());

        var start = () => app.StartAsync();

        await start.Should().NotThrowAsync();
        await app.StopAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_host_started_with_a_retention_that_is_not_positive_fails_naming_the_option(int hours)
    {
        await using var app = BuildApp(services =>
        {
            services.AddInMemoryIdempotencyStore();
            services.Configure<IdempotencyOptions>(options => options.Retention = TimeSpan.FromHours(hours));
        });

        var start = () => app.StartAsync();

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("IdempotencyOptions.Retention");
    }

    [Fact]
    public void A_test_host_built_with_a_retention_that_is_not_positive_fails_naming_the_option()
    {
        var build = () => BlueprintTestHostBuilder<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>.Create()
            .ConfigureServices(static services =>
            {
                services.AddInMemoryIdempotencyStore();
                services.Configure<IdempotencyOptions>(static options => options.Retention = TimeSpan.Zero);
            })
            .Build();

        build.Should().Throw<InvalidOperationException>().WithMessage("*IdempotencyOptions.Retention*");
    }

    [Fact]
    public void A_test_host_built_with_no_store_fails_naming_the_operations()
    {
        var build = () => BlueprintTestHostBuilder<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>.Create().Build();

        build.Should().Throw<InvalidOperationException>().WithMessage("*CreateIdempotentWidget*");
    }

    [Fact]
    public async Task An_http_test_host_built_with_no_store_fails_naming_the_operations()
    {
        var build = () => BlueprintHttpTestHostBuilder<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>.Create()
            .ConfigureServices(static services => services.AddSingleton<IResourceAuthorizationProvider, PermitAllResourceAuthorizationProvider>())
            .BuildAsync();

        (await build.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("CreateIdempotentWidget");
    }

    [Fact]
    public void A_test_host_built_with_a_store_builds()
    {
        var build = () => BlueprintTestHostBuilder<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>.Create()
            .ConfigureServices(static services => services.AddInMemoryIdempotencyStore())
            .Build();

        build.Should().NotThrow();
    }

    [Fact]
    public void The_first_call_with_no_store_names_the_operation_and_how_to_register_one()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<IUnitOfWork>());

        using var provider = services.BuildServiceProvider();
        var app = new IntegrationTestBlueprintApp();
        var user = Substitute.For<IUserAuthorisationContext>();
        user.Id.Returns("user-1");

        var context = new ApiOperationContext(provider, app, app.FindOperation(typeof(CreateIdempotentWidgetCommand)), CancellationToken.None)
        {
            Operation = new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") },
            HttpContext = new DefaultHttpContext(),
            UserAuthorisationContext = user,
        };

        var create = () => PipelineHelpers.CreateIdempotentRequest(context, Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), "IdempotencyKey");

        create.Should().Throw<InvalidOperationException>()
            .WithMessage("*CreateIdempotentWidget*AddMartenIdempotencyStore*AddInMemoryIdempotencyStore*");
    }

    private static WebApplication BuildApp(Action<IServiceCollection> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>();
        configure(builder.Services);

        return builder.Build();
    }

    private sealed class AppWithoutIdempotentOperations : BlueprintApp;
}
