using System.Text;
using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tenancy;
using Blueprint.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #242: an app that opts in with <c>UseIdempotencyKeys()</c> answers a repeat of a request to any of its eligible
/// commands, which declare no <c>[IdempotencyKey]</c> property, from the key the request sends, with the first answer
/// (ADR 0003, App-wide keys). An app that does not opt in, and a request without a key, run exactly as before.
/// </summary>
public class AppWideIdempotencyKeyIntegrationTests
{
    private const string TestUserHeader = "X-Test-User";

    [Fact]
    public async Task An_opted_in_app_answers_a_repeat_with_the_same_key_from_the_record_and_runs_the_handler_once()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());

        var first = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");
        var repeat = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");

        first.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1");
        repeat.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1");
        repeat.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle()
            .Which.Id.Should().Be("Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateAppWideWidgetCommand/user-1/key-1");
    }

    [Fact]
    public async Task A_command_delivered_as_a_message_runs_without_a_key_though_its_app_requires_keys()
    {
        // Blueprint.Rebus marks a subscribed command anonymous, at start-up or when it activates the handler, and a delivery
        // has no key and no caller. Such a command used to keep the app-wide key, so with RequireIdempotencyKeys() every
        // delivery was refused with a 400.
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys().RequireIdempotencyKeys());
        app.FindOperation(typeof(CreateAppWideWidgetCommand)).AnonymousAccessAllowed = true;

        var delivered = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: null);

        delivered.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_body_property_hiding_a_header_bound_one_stays_in_the_request_hash()
    {
        // The command's own Key, from the body, hides its base's Key, bound from the header. The base's attribute used to be
        // found, so the command's Key was left out of the hash and a changed Key under a used key was replayed.
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());

        await SendAsync(provider, app, new CreateAppWideHiddenHeaderWidgetCommand { Key = "first" }, key: "key-1");
        var changed = await SendAsync(provider, app, new CreateAppWideHiddenHeaderWidgetCommand { Key = "second" }, key: "key-1");

        changed.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(422);
    }

    [Fact]
    public async Task An_opted_in_app_refuses_the_same_key_with_a_different_request_with_a_422()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());

        await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");
        var changed = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "second" }, key: "key-1");

        changed.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(422);
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Without_a_store_the_startup_check_names_the_commands_an_opted_in_app_covers(bool optedIn)
    {
        var services = new ServiceCollection();
        services.AddSingleton<BlueprintApp>(App(optedIn ? static builder => builder.UseIdempotencyKeys() : null));
        using var provider = services.BuildServiceProvider();

        var verify = () => Blueprint.Runtime.Idempotency.IdempotencyStoreStartupCheck.Verify(provider);

        // The app's declared keys fail the check either way; the covered command is named only when the app opts in.
        var message = verify.Should().Throw<InvalidOperationException>().Which.Message;
        message.Contains("CreateAppWideWidget", StringComparison.Ordinal).Should().Be(optedIn);
        message.Should().NotContain("CreateAppWideUnsavedWidget", "a command the app's key does not cover stores nothing");
    }

    [Fact]
    public async Task An_opted_in_app_runs_a_request_without_a_key_as_before()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());

        await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: null);
        await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: null);

        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_app_that_does_not_opt_in_runs_every_request_as_before_whatever_key_it_sends()
    {
        await using var provider = BuildProvider();
        var app = App(configure: null);

        await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");
        var repeat = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");

        repeat.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-2");
        repeat.Context.HttpContext!.Response.Headers.ContainsKey("Idempotent-Replayed").Should().BeFalse();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();

        var descriptor = app.FindOperation(typeof(CreateAppWideWidgetCommand));
        descriptor.AppWideIdempotencyKeyEligible.Should().BeTrue();
        descriptor.AppWideIdempotencyKey.Should().BeFalse();
        descriptor.IdempotencyStoreRequired.Should().BeFalse();
    }

    [Fact]
    public void UseIdempotencyKeys_covers_the_eligible_commands_of_its_own_app_and_requires_a_store_for_them()
    {
        var app = App(static builder => builder.UseIdempotencyKeys());

        var covered = app.FindOperation(typeof(CreateAppWideWidgetCommand));
        covered.AppWideIdempotencyKey.Should().BeTrue();
        covered.IdempotencyStoreRequired.Should().BeTrue("the startup check then lists it when no store is registered");

        var unsaved = app.FindOperation(typeof(CreateAppWideUnsavedWidgetCommand));
        unsaved.AppWideIdempotencyKeyEligible.Should().BeFalse("it has [DoNotSaveChanges], so it is skipped, not refused");
        unsaved.AppWideIdempotencyKey.Should().BeFalse();
        unsaved.IdempotencyStoreRequired.Should().BeFalse();

        // A declared key is its own: the app-wide key leaves it as it is.
        var declared = app.FindOperation(typeof(CreateIdempotentWidgetCommand));
        declared.AppWideIdempotencyKey.Should().BeFalse();
        declared.IdempotencyStoreRequired.Should().BeTrue();

        App(configure: null).FindOperation(typeof(CreateAppWideWidgetCommand)).AppWideIdempotencyKey.Should().BeFalse("another registration of the app did not opt in");
    }

    [Fact]
    public async Task An_ineligible_command_of_an_opted_in_app_runs_as_before_with_a_key()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());

        await SendAsync(provider, app, new CreateAppWideUnsavedWidgetCommand { Name = "first" }, key: "key-1");
        var repeat = await SendAsync(provider, app, new CreateAppWideUnsavedWidgetCommand { Name = "first" }, key: "key-1");

        repeat.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-2");
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task RequireIdempotencyKeys_with_UseIdempotencyKeys_refuses_a_request_without_a_key_with_a_400()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys().RequireIdempotencyKeys());

        var refused = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: null);

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400);
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_refused_save_of_a_request_with_a_key_is_rerun_and_one_without_a_key_is_not()
    {
        // The rerun a key brings answers a concurrent duplicate. Without a key, or in an app that did not opt in, a refused save
        // is answered as the operation itself says: this one names no [RetryOn], so it fails.
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());
        var conflicts = provider.GetRequiredService<SaveConflicts>();

        conflicts.Left = 1;
        var withKey = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");

        conflicts.Left = 1;
        var withoutKey = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: null);

        conflicts.Left = 1;
        var notOptedIn = await SendAsync(provider, App(configure: null), new CreateAppWideWidgetCommand { Name = "first" }, key: "key-2");

        withKey.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        withoutKey.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Which.HttpStatus.Should().Be(409, "the refused save is answered, not rerun");
        notOptedIn.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Which.HttpStatus.Should().Be(409, "the refused save is answered, not rerun");
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(4, "only the request with a key to an opted-in app was rerun");
    }

    [Fact]
    public async Task A_clash_with_a_concurrent_winner_of_the_same_request_is_rerun_and_replays_the_winners_result()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        OperationResult? winner = null;

        // The winner commits the key between the loser's lookup and its save, so the loser's save clashes.
        probe.OnHandle = () =>
        {
            probe.OnHandle = null;
            winner = SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1").GetAwaiter().GetResult().Result;
        };

        var loser = await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1");

        winner.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1");
        loser.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1", "the rerun answers with the winner's result");
        loser.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        probe.Saves.Should().Be(1);
    }

    [Fact]
    public async Task A_nested_execution_ignores_the_key_its_root_was_sent()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());

        await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1", nested: true);
        await SendAsync(provider, app, new CreateAppWideWidgetCommand { Name = "first" }, key: "key-1", nested: true);

        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_opted_in_app_replays_a_resource_event_with_its_data_from_the_record()
    {
        await using var provider = BuildProvider();
        var app = App(static builder => builder.UseIdempotencyKeys());
        var probe = provider.GetRequiredService<IdempotencyProbe>();

        var first = await SendAsync(provider, app, new CreateAppWideResourceWidgetCommand { Name = "first" }, key: "key-1");
        var repeat = await SendAsync(provider, app, new CreateAppWideResourceWidgetCommand { Name = "first" }, key: "key-1");

        first.Result.Should().BeOfType<ResourceEventResult<IdempotentWidgetApiResource>>();
        var replayed = repeat.Result.Should().BeOfType<ResourceEventResult<IdempotentWidgetApiResource>>().Subject;
        replayed.ResourceId.Should().Be("widget-1");
        replayed.Content.Name.Should().Be("first");
        repeat.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public void A_command_whose_resource_event_is_self_queried_is_skipped_by_an_opted_in_app()
    {
        // Its data is loaded after the save, so a record could not hold it: a declared key is refused (BPP012), and the
        // app-wide key leaves it out.
        var app = App(static builder => builder.UseIdempotencyKeys());

        app.FindOperation(typeof(CreateAppWideSelfQueriedWidgetCommand)).AppWideIdempotencyKey.Should().BeFalse();
    }

    [Fact]
    public async Task Over_http_a_command_that_binds_the_key_header_itself_replays_a_repeat_sent_quoted_then_bare()
    {
        // The property holds the header as sent, quoted or not, while the key is unquoted. The property used to be in the
        // request hash, so the same key sent bare after quoted was taken for a different request and refused with a 422.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, static builder => builder.UseIdempotencyKeys());

        var (_, firstBody, _) = await PostAsync(host, "api/app-wide-idempotency/header-bound-widgets", """{"name":"first"}""", key: "\"key-1\"");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/app-wide-idempotency/header-bound-widgets", """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().Be(firstBody);
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public async Task Over_http_a_header_bound_property_its_JSON_renames_stays_out_of_the_request_hash()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, static builder => builder.UseIdempotencyKeys());

        var (_, firstBody, _) = await PostAsync(host, "api/app-wide-idempotency/renamed-header-bound-widgets", """{"name":"first"}""", key: "\"key-1\"");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/app-wide-idempotency/renamed-header-bound-widgets", """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().Be(firstBody);
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public async Task Over_http_a_command_that_binds_the_key_header_to_two_properties_replays_a_repeat_sent_quoted_then_bare()
    {
        // Only the first property bound to the header used to be left out of the request hash, so the second, holding the
        // key as sent, made the same key sent bare after quoted a different request, refused with a 422.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, static builder => builder.UseIdempotencyKeys());

        var (_, firstBody, _) = await PostAsync(host, "api/app-wide-idempotency/twice-header-bound-widgets", """{"name":"first"}""", key: "\"key-1\"");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/app-wide-idempotency/twice-header-bound-widgets", """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().Be(firstBody);
        probe.Handled.Should().Be(1);
    }

    [Theory]
    [InlineData("api/app-wide-idempotency/no-content-widgets", 204)]
    [InlineData("api/app-wide-idempotency/accepted-widgets", 202)]
    public async Task Over_http_a_command_answering_with_no_body_replays_a_repeat_with_its_status(string path, int status)
    {
        // A bare HttpNoContentResult or HttpAcceptedResult used to be left unrecorded, so a repeat ran and saved again.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, static builder => builder.UseIdempotencyKeys());

        var (firstStatus, _, _) = await PostAsync(host, path, """{"name":"first"}""", key: "key-1");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, path, """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        firstStatus.Should().Be(status);
        repeatStatus.Should().Be(status);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().BeEmpty();
        probe.Handled.Should().Be(1);
    }

    [Theory]
    [InlineData("key\t1")]
    [InlineData("\"   \"")]
    public async Task Over_http_an_app_wide_key_that_is_not_a_key_is_refused_with_the_idempotency_400_before_the_handler_runs(string key)
    {
        // #250: the app-wide key is read through the one check a declared key's is, so a tab, which a string key allowed,
        // is refused as one of only spaces is.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, static builder => builder.UseIdempotencyKeys());

        var (status, body, _) = await PostAsync(host, "api/app-wide-idempotency/widgets", """{"name":"first"}""", key: key);

        status.Should().Be(400);
        using var problem = System.Text.Json.JsonDocument.Parse(body);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_invalid");
        probe.Handled.Should().Be(0);
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task Over_http_an_opted_in_app_replays_a_repeat_by_its_Idempotency_Key_header_quoted_or_bare()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, static builder => builder.UseIdempotencyKeys());

        var (firstStatus, firstBody, first) = await PostAsync(host, "api/app-wide-idempotency/widgets", """{"name":"first"}""", key: "\"key-1\"");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/app-wide-idempotency/widgets", """{"name":"first"}""", key: "key-1");
        var (changedStatus, _, _) = await PostAsync(host, "api/app-wide-idempotency/widgets", """{"name":"second"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        firstStatus.Should().Be(200);
        first.Contains("Idempotent-Replayed").Should().BeFalse();
        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().Be(firstBody);
        changedStatus.Should().Be(422);
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public async Task Over_http_an_app_that_does_not_opt_in_ignores_the_header()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe, configure: null);

        await PostAsync(host, "api/app-wide-idempotency/widgets", """{"name":"first"}""", key: "key-1");
        var (status, _, repeat) = await PostAsync(host, "api/app-wide-idempotency/widgets", """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        status.Should().Be(200);
        repeat.Contains("Idempotent-Replayed").Should().BeFalse();
        probe.Handled.Should().Be(2);
    }

    private static IntegrationTestBlueprintApp App(Action<BlueprintServiceBuilder>? configure)
    {
        using var services = new ServiceCollection().AddLogging().AddIntegrationTestBlueprintApi(configure).BuildServiceProvider();

        return services.GetRequiredService<IntegrationTestBlueprintApp>();
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();

        services.AddSingleton<IdempotencyProbe>();
        services.AddSingleton<SaveConflicts>();
        services.AddSingleton<ITenantAccessor, AsyncLocalTenantAccessor>();

        // What runs a resource event's self query.
        services.AddSingleton<BlueprintAppExecutor>(static sp => new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, new IntegrationTestBlueprintApp(), sp));
        AddLinkGeneration(services);

        // The store wraps the unit of work registered before it, so its records are written by that save.
        services.AddScoped<IUnitOfWork, ConflictingUnitOfWork>();
        services.AddInMemoryIdempotencyStore();

        return services.BuildServiceProvider();
    }

    private static async Task<(OperationResult Result, ApiOperationContext Context)> SendAsync(
        ServiceProvider provider,
        IntegrationTestBlueprintApp app,
        IOperation operation,
        string? key,
        bool nested = false)
    {
        await using var scope = provider.CreateAsyncScope();

        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(operation.GetType()), CancellationToken.None)
        {
            Operation = operation,
            HttpContext = new DefaultHttpContext(),
            BaseUri = "https://api.example.test/",
            SkipAuthorisation = true,
            UserAuthorisationContext = User("user-1"),

            // An in-process caller sets the key on the context, as an HTTP request sends it in its header.
            IdempotencyKey = key is null ? null : Blueprint.Idempotency.IdempotencyKey.Parse(key),
        };

        if (nested)
        {
            // A nested context shares its root's request, and so its Idempotency-Key header.
            context.HttpContext.Request.Headers["Idempotency-Key"] = key;
            context = context.CreateNested(operation, skipAuthorisation: true);
        }

        var executor = new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, app, provider);
        var result = await executor.GetPipeline(operation.GetType()).ExecuteAsync(context);

        return (result, context);
    }

    private static IUserAuthorisationContext User(string id)
    {
        var user = Substitute.For<IUserAuthorisationContext>();
        user.Id.Returns(id);

        return user;
    }

    private static async Task<Http.KestrelTestHost> StartHostAsync(IdempotencyProbe probe, Action<BlueprintServiceBuilder>? configure)
    {
        var app = App(configure);

        return await Http.KestrelTestHost.StartAsync(services => AddLinkGeneration(services)
            .AddSingleton(app)
            .AddSingleton(probe)
            .AddSingleton<SaveConflicts>()
            .AddSingleton<IStartupFilter, TestUserStartupFilter>()
            .AddSingleton<IUserAuthorisationContextFactory, TestUserContextFactory>()
            .AddScoped<IUnitOfWork, ConflictingUnitOfWork>()
            .AddInMemoryIdempotencyStore());
    }

    private static IServiceCollection AddLinkGeneration(IServiceCollection services)
    {
        return services
            .AddLogging()
            .AddScoped<IResourceLinkGenerator, EntityOperationResourceLinkGenerator>()
            .AddScoped<IApiAuthoriserAggregator, ApiAuthoriserAggregator>();
    }

    private static async Task<(int Status, string Body, System.Net.Http.Headers.HttpResponseHeaders Headers)> PostAsync(
        Http.KestrelTestHost host,
        string path,
        string json,
        string? key)
    {
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, path)
        {
            Content = new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json"),
        };

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        request.Headers.Add(TestUserHeader, "user-1");

        var response = await host.Client.SendAsync(request);

        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers);
    }

    /// <summary>Signs the request in as the user its test header names, ahead of the app's own middleware.</summary>
    private sealed class TestUserStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(static (httpContext, nextMiddleware) =>
                {
                    if (httpContext.Request.Headers.TryGetValue(TestUserHeader, out var user))
                    {
                        httpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, user.ToString())],
                            authenticationType: "Test"));
                    }

                    return nextMiddleware(httpContext);
                });

                next(app);
            };
        }
    }

    private sealed class TestUserContextFactory : IUserAuthorisationContextFactory
    {
        public Task<IUserAuthorisationContext?> CreateContextAsync(System.Security.Claims.ClaimsIdentity identity, CancellationToken cancellationToken)
        {
            return Task.FromResult<IUserAuthorisationContext?>(User(identity.Name!));
        }
    }

    /// <summary>Refuses as many saves as <see cref="SaveConflicts.Left"/> says, as a clash with another writer would.</summary>
    private sealed class ConflictingUnitOfWork(IdempotencyProbe probe, SaveConflicts conflicts) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (conflicts.Left > 0)
            {
                conflicts.Left--;
                throw new ConcurrencyConflictException("Another writer saved first.", new InvalidOperationException("clash"));
            }

            probe.Save();
            return Task.CompletedTask;
        }
    }
}

/// <summary>How many more unit of work saves an app-wide key test refuses.</summary>
public sealed class SaveConflicts
{
    /// <summary>Gets or sets how many more saves are refused.</summary>
    public int Left { get; set; }
}

/// <summary>Makes a widget, declaring no idempotency key: an app that opts in gives it the app-wide one.</summary>
[RootLink("/app-wide-idempotency/widgets")]
[HttpPost]
public partial class CreateAppWideWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget without saving, so it cannot take an idempotency key: an opted-in app skips it.</summary>
[RootLink("/app-wide-idempotency/unsaved-widgets")]
[HttpPost]
[DoNotSaveChanges]
public partial class CreateAppWideUnsavedWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideUnsavedWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget, binding the <c>Idempotency-Key</c> header to a property of its own without <c>[IdempotencyKey]</c>.</summary>
[RootLink("/app-wide-idempotency/header-bound-widgets")]
[HttpPost]
public partial class CreateAppWideHeaderBoundWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the header, which the handler reads for its own purposes.</summary>
    [FromHeader("Idempotency-Key")]
    public string? RequestKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideHeaderBoundWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget, binding the <c>Idempotency-Key</c> header to a property its JSON names differently.</summary>
[RootLink("/app-wide-idempotency/renamed-header-bound-widgets")]
[HttpPost]
public partial class CreateAppWideRenamedHeaderBoundWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the header, which the handler reads for its own purposes.</summary>
    [FromHeader("Idempotency-Key")]
    [System.Text.Json.Serialization.JsonPropertyName("sentKey")]
    public string? RequestKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideRenamedHeaderBoundWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget, binding the <c>Idempotency-Key</c> header to two properties of its own.</summary>
[RootLink("/app-wide-idempotency/twice-header-bound-widgets")]
[HttpPost]
public partial class CreateAppWideTwiceHeaderBoundWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the header, which the handler reads for its own purposes.</summary>
    [FromHeader("Idempotency-Key")]
    public string? RequestKey { get; set; }

    /// <summary>Gets or sets the header again, under another name.</summary>
    [FromHeader("idempotency-key")]
    public string? SentKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideTwiceHeaderBoundWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget and answers with a bare 204, declaring no idempotency key.</summary>
[RootLink("/app-wide-idempotency/no-content-widgets")]
[HttpPost]
public partial class CreateAppWideNoContentWidgetCommand : ICommand<Blueprint.Runtime.Http.HttpNoContentResult>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>No content.</returns>
    public static Task<Blueprint.Runtime.Http.HttpNoContentResult> HandleAsync(CreateAppWideNoContentWidgetCommand command, IdempotencyProbe probe)
    {
        probe.Handle();

        return Task.FromResult(new Blueprint.Runtime.Http.HttpNoContentResult());
    }
}

/// <summary>Makes a widget and answers with a bare 202, declaring no idempotency key.</summary>
[RootLink("/app-wide-idempotency/accepted-widgets")]
[HttpPost]
public partial class CreateAppWideAcceptedWidgetCommand : ICommand<Blueprint.Runtime.Http.HttpAcceptedResult>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>Accepted.</returns>
    public static Task<Blueprint.Runtime.Http.HttpAcceptedResult> HandleAsync(CreateAppWideAcceptedWidgetCommand command, IdempotencyProbe probe)
    {
        probe.Handle();

        return Task.FromResult(new Blueprint.Runtime.Http.HttpAcceptedResult());
    }
}

/// <summary>A base whose <c>Key</c> is bound from the <c>Idempotency-Key</c> header.</summary>
public abstract class HeaderKeyedWidgetCommandBase
{
    /// <summary>Gets or sets the header.</summary>
    [FromHeader("Idempotency-Key")]
    public string? Key { get; set; }
}

/// <summary>Makes a widget, hiding its base's header-bound <c>Key</c> with a <c>Key</c> of its own read from the body.</summary>
[RootLink("/app-wide-idempotency/hidden-header-widgets")]
[HttpPost]
public partial class CreateAppWideHiddenHeaderWidgetCommand : HeaderKeyedWidgetCommandBase, ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the widget's key, part of the request.</summary>
    public new string Key { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideHiddenHeaderWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Key }));
    }
}

/// <summary>Makes a widget and answers with a created event carrying it, declaring no idempotency key.</summary>
[RootLink("/app-wide-idempotency/resource-widgets")]
[HttpPost]
public partial class CreateAppWideResourceWidgetCommand : ICommand<ResourceEventResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The created event.</returns>
    public static Task<ResourceEventResult<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideResourceWidgetCommand command, IdempotencyProbe probe)
    {
        var id = "widget-" + probe.Handle();

        return Task.FromResult(new ResourceEventResult<IdempotentWidgetApiResource>(ChangeType.Created, "appWideWidget.created", id, new IdempotentWidgetApiResource { Id = id, Name = command.Name }));
    }
}

/// <summary>Makes a widget and answers with a self-queried created event, which a record cannot hold.</summary>
[RootLink("/app-wide-idempotency/self-queried-widgets")]
[HttpPost]
public partial class CreateAppWideSelfQueriedWidgetCommand : ICommand<ResourceCreated<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The created event.</returns>
    public static Task<ResourceCreated<IdempotentWidgetApiResource>> HandleAsync(CreateAppWideSelfQueriedWidgetCommand command, IdempotencyProbe probe)
    {
        _ = command;

        return Task.FromResult(new ResourceCreated<IdempotentWidgetApiResource>(new GetIdempotentWidgetQuery { Id = "widget-" + probe.Handle() }));
    }
}
