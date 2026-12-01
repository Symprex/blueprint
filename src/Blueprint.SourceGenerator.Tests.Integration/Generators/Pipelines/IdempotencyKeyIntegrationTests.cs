using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Blueprint.Authorization;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tenancy;
using Blueprint.Testing;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #203: an operation with an <c>[IdempotencyKey]</c> property answers a repeat of a request it has already answered
/// with the first answer, from the record its first answer saved with its change, without running its handler again: its
/// status, headers and content restored, its links made again for the request it answers, and
/// <c>Idempotent-Replayed: true</c> added (ADR 0002).
/// </summary>
public class IdempotencyKeyIntegrationTests
{
    private const string TestUserHeader = "X-Test-User";

    [Fact]
    public async Task Over_http_a_repeat_with_the_same_key_gets_the_first_answer_and_the_handler_runs_once()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, firstBody, first) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        probe.Handled.Should().Be(1, "the repeat is answered from the record, not by the handler");

        firstStatus.Should().Be(200);
        first.Contains("Idempotent-Replayed").Should().BeFalse();
        first.GetValues("X-Widget-Version").Should().Equal("3");

        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeat.GetValues("X-Widget-Version").Should().Equal("3");
        repeatBody.Should().Be(firstBody);

        using var body = JsonDocument.Parse(repeatBody);
        body.RootElement.GetProperty("Name").GetString().Should().Be("first");

        // This host's app writes with its serializer context's default options, so a link's members are Pascal-cased.
        body.RootElement.GetProperty("$links").GetProperty("self").GetProperty("Href").GetString()
            .Should().EndWith("/idempotency/widgets/widget-1", "the replay's links are made again, by the link step's own helper");
    }

    [Fact]
    public async Task Over_http_a_created_result_is_replayed_as_a_201_with_its_body()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, firstBody, _) = await PostAsync(host, "api/idempotency/created-widgets", """{"name":"made"}""", key: "key-1");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/idempotency/created-widgets", """{"name":"made"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        probe.Handled.Should().Be(1);
        firstStatus.Should().Be(201);
        repeatStatus.Should().Be(201);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().Be(firstBody);
    }

    [Fact]
    public async Task A_replay_makes_its_links_for_the_request_it_answers_rather_than_keep_the_first_ones()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"), baseUri: "https://first.example.test/");
        var replay = await SendAsync(provider, app, Widget("key-1"), baseUri: "https://second.example.test/");

        var widget = replay.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Subject.Content;
        widget.Links["self"].Href.Should().Be("https://second.example.test/idempotency/widgets/widget-1");
        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Fact]
    public async Task The_record_holds_the_status_headers_content_before_its_links_the_request_hash_and_a_days_expiry()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

        await using var provider = BuildProvider(services => services.AddSingleton<TimeProvider>(new FixedTimeProvider(now)));
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = "key-1", Name = "first", OwnerId = "owner-1" });

        var record = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Subject;
        record.Id.Should().Be("CreateIdempotentWidget/user-1/key-1");
        record.StatusCode.Should().Be(200);
        record.Headers.Should().Equal(new Dictionary<string, string> { ["X-Widget-Version"] = "3" });
        record.CreatedAt.Should().Be(now);
        record.ExpiresAt.Should().Be(now.AddHours(24));

        // Written before the link step: links made from this request's base URI would be stale for another's.
        using var content = JsonDocument.Parse(record.Content!);
        content.RootElement.GetProperty("Name").GetString().Should().Be("first");
        content.RootElement.GetProperty("$links").EnumerateObject().Should().BeEmpty();

        // The operation as the app serialises it, without its key or the property its caller's auth context fills.
        record.RequestHash.Should().Be(Sha256Hex("""{"Name":"first"}"""));
    }

    [Fact]
    public async Task Requests_that_differ_only_in_their_key_or_auth_context_hash_the_same_and_any_other_difference_does_not()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = "key-1", Name = "first", OwnerId = "owner-1" });
        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = "key-2", Name = "first", OwnerId = "owner-2" });
        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = "key-3", Name = "second", OwnerId = "owner-1" });

        var hashes = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed
            .OrderBy(static r => r.Id, StringComparer.Ordinal)
            .Select(static r => r.RequestHash)
            .ToList();

        hashes.Should().HaveCount(3);
        hashes[1].Should().Be(hashes[0]);
        hashes[2].Should().NotBe(hashes[0]);
    }

    [Fact]
    public async Task A_created_result_is_replayed_as_a_created_result_with_the_same_content()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentCreatedWidgetCommand { IdempotencyKey = "key-1", Name = "made" });
        var replay = await SendAsync(provider, app, new CreateIdempotentCreatedWidgetCommand { IdempotencyKey = "key-1", Name = "made" });

        var widget = replay.Result.Should().BeOfType<CreatedResult<IdempotentWidgetApiResource>>().Subject.Content;
        widget.Id.Should().Be("widget-1");
        widget.Name.Should().Be("made");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Fact]
    public async Task An_operation_with_no_result_is_replayed_without_running_its_handler()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new ArchiveIdempotentWidgetsCommand { IdempotencyKey = "key-1" });
        var replay = await SendAsync(provider, app, new ArchiveIdempotentWidgetsCommand { IdempotencyKey = "key-1" });

        replay.Result.Should().BeSameAs(NoResultOperationResult.Instance);
        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);

        var record = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Subject;
        record.StatusCode.Should().Be(200);
        record.Content.Should().BeNull();
    }

    [Fact]
    public async Task A_status_code_result_is_replayed_with_its_status()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = "key-1" });
        var replay = await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = "key-1" });

        replay.Result.Should().BeSameAs(StatusCodeResult.Accepted.Instance);
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Which.StatusCode.Should().Be(202);
    }

    [Fact]
    public async Task A_status_code_result_of_a_status_with_no_shared_instance_is_replayed_with_its_status()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        provider.GetRequiredService<IdempotencyProbe>().Answer = new MultiStatusResult();

        await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = "key-1" });
        var replay = await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = "key-1" });

        replay.Result.Should().BeAssignableTo<StatusCodeResult>().Which.StatusCode.Should().Be(207);
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Fact]
    public async Task A_nested_execution_ignores_the_key_its_root_owns_the_save()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        await using var scope = provider.CreateAsyncScope();
        var root = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(typeof(ArchiveIdempotentWidgetsCommand)), CancellationToken.None)
        {
            HttpContext = new DefaultHttpContext(),
            BaseUri = "https://api.example.test/",
            UserAuthorisationContext = User("user-1"),
        };
        var executor = new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, app, provider);

        for (var i = 0; i < 2; i++)
        {
            var nested = root.CreateNested(Widget("key-1"), skipAuthorisation: true);
            var result = await executor.GetPipeline(typeof(CreateIdempotentWidgetCommand)).ExecuteAsync(nested);

            result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        }

        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_caller_sending_the_same_key_is_not_answered_with_the_first_callers_result()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"), caller: "user-1");
        var other = await SendAsync(provider, app, Widget("key-1"), caller: "user-2");

        other.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-2");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Select(static r => r.Id)
            .Should().BeEquivalentTo("CreateIdempotentWidget/user-1/key-1", "CreateIdempotentWidget/user-2/key-1");
    }

    [Fact]
    public async Task The_same_key_in_another_tenant_is_not_answered_with_the_first_tenants_result()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var tenants = provider.GetRequiredService<ITenantAccessor>();

        tenants.Current = "tenant-a";
        await SendAsync(provider, app, Widget("key-1"));
        tenants.Current = "tenant-b";
        var other = await SendAsync(provider, app, Widget("key-1"));

        other.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-2");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);

        var records = provider.GetRequiredService<InMemoryIdempotencyRecords>();
        records.Find("tenant-a", "CreateIdempotentWidget/user-1/key-1").Should().NotBeNull();
        records.Find("tenant-b", "CreateIdempotentWidget/user-1/key-1").Should().NotBeNull();
    }

    [Fact]
    public async Task A_failed_attempt_records_nothing_so_a_retry_runs_the_handler_again()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        probe.FailuresLeft = 1;

        var failed = await SendAsync(provider, app, Widget("key-1"));
        var retried = await SendAsync(provider, app, Widget("key-1"));
        var replayed = await SendAsync(provider, app, Widget("key-1"));

        failed.Result.Should().BeOfType<UnhandledExceptionResult>();
        retried.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1");
        replayed.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1");
        probe.Attempts.Should().Be(2, "the failed attempt and its retry ran the handler; the repeat after them did not");
    }

    [Fact]
    public async Task A_request_with_no_caller_is_refused_rather_than_answered_from_a_record_any_caller_could_share()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, Widget("key-1"), caller: null);

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("CreateIdempotentWidget");
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused_rather_than_sharing_its_id_with_every_other_anonymous_caller()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var anonymous = User("anonymous");
        anonymous.IsAnonymous.Returns(true);

        var refused = await SendAsync(provider, app, Widget("key-1"), configure: context => context.UserAuthorisationContext = anonymous);

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<InvalidOperationException>();
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_store_with_no_unit_of_work_to_write_its_records_is_refused_before_the_handler_runs()
    {
        // With no IUnitOfWork the pipeline makes no save, so no record would ever be written and every repeat would run.
        var services = new ServiceCollection();
        services.AddSingleton<IdempotencyProbe>();
        AddLinkGeneration(services);
        services.AddScoped(static _ => Substitute.For<IIdempotencyStore>());
        await using var provider = services.BuildServiceProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, Widget("key-1"));

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("IUnitOfWork");
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_resource_event_result_is_refused_before_the_save_rather_than_left_unrecorded()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, new CreateIdempotentWidgetEventCommand { IdempotencyKey = "key-1" });

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<NotSupportedException>();
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        probe.Attempts.Should().Be(1);
        probe.Saves.Should().Be(0, "nothing the handler did is committed without its record");
    }

    [Fact]
    public async Task A_replay_is_logged_with_the_operation_it_answered_for()
    {
        var logged = new List<string>();

        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"));
        await SendAsync(provider, app, Widget("key-1"), loggerFactory: new RecordingLoggerFactory(logged));

        logged.Should().Contain(static message => message.Contains("CreateIdempotentWidget", StringComparison.Ordinal)
            && message.Contains("idempotency record", StringComparison.Ordinal));
    }

    private static CreateIdempotentWidgetCommand Widget(string key)
    {
        return new CreateIdempotentWidgetCommand { IdempotencyKey = key, Name = "first" };
    }

    private static string Sha256Hex(string json)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static ServiceProvider BuildProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();

        services.AddSingleton<IdempotencyProbe>();
        services.AddSingleton<ITenantAccessor, AsyncLocalTenantAccessor>();
        AddLinkGeneration(services);
        configure?.Invoke(services);

        // The store wraps the unit of work registered before it, so its records are written by that save.
        services.AddScoped<IUnitOfWork, ProbeUnitOfWork>();
        services.AddInMemoryIdempotencyStore();

        return services.BuildServiceProvider();
    }

    private static async Task<(OperationResult Result, ApiOperationContext Context)> SendAsync(
        ServiceProvider provider,
        IntegrationTestBlueprintApp app,
        IOperation operation,
        string? caller = "user-1",
        string baseUri = "https://api.example.test/",
        Action<ApiOperationContext>? configure = null,
        ILoggerFactory? loggerFactory = null)
    {
        await using var scope = provider.CreateAsyncScope();

        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(operation.GetType()), CancellationToken.None)
        {
            Operation = operation,
            HttpContext = new DefaultHttpContext(),
            BaseUri = baseUri,
            SkipAuthorisation = true,
            UserAuthorisationContext = caller is null ? null : User(caller),
        };

        configure?.Invoke(context);

        var executor = new IntegrationTestBlueprintAppExecutor(loggerFactory ?? NullLoggerFactory.Instance, app, provider);
        var result = await executor.GetPipeline(operation.GetType()).ExecuteAsync(context);

        return (result, context);
    }

    private static IUserAuthorisationContext User(string id)
    {
        var user = Substitute.For<IUserAuthorisationContext>();
        user.Id.Returns(id);

        return user;
    }

    private static async Task<Http.KestrelTestHost> StartHostAsync(IdempotencyProbe probe)
    {
        return await Http.KestrelTestHost.StartAsync(services => AddLinkGeneration(services)
            .AddSingleton(probe)
            .AddSingleton<IStartupFilter, TestUserStartupFilter>()
            .AddSingleton<IUserAuthorisationContextFactory, TestUserContextFactory>()
            .AddScoped<IUnitOfWork, ProbeUnitOfWork>()
            .AddInMemoryIdempotencyStore());
    }

    /// <summary>What the link step makes a resource's links with, as <c>LinkPopulationModuleIntegrationTests</c> registers it.</summary>
    private static IServiceCollection AddLinkGeneration(IServiceCollection services)
    {
        return services
            .AddLogging()
            .AddScoped<Blueprint.Http.IResourceLinkGenerator, Blueprint.Http.EntityOperationResourceLinkGenerator>()
            .AddScoped<IApiAuthoriserAggregator, ApiAuthoriserAggregator>();
    }

    private static async Task<(int Status, string Body, System.Net.Http.Headers.HttpResponseHeaders Headers)> PostAsync(
        Http.KestrelTestHost host,
        string path,
        string json,
        string key)
    {
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, path)
        {
            Content = new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json"),
        };

        request.Headers.Add("Idempotency-Key", key);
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

    private sealed class ProbeUnitOfWork(IdempotencyProbe probe) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            probe.Save();
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }

    private sealed class RecordingLoggerFactory(List<string> messages) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName)
        {
            return new RecordingLogger(messages);
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class RecordingLogger(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (messages)
            {
                messages.Add(formatter(state, exception));
            }
        }
    }
}

/// <summary>What the idempotent operations under test did.</summary>
public sealed class IdempotencyProbe
{
    private int _attempts;
    private int _handled;
    private int _saves;

    /// <summary>Gets how many times a handler ran, failed or not.</summary>
    public int Attempts => this._attempts;

    /// <summary>Gets how many times a handler ran to a result.</summary>
    public int Handled => this._handled;

    /// <summary>Gets how many unit of work saves were made.</summary>
    public int Saves => this._saves;

    /// <summary>Gets or sets how many more handler runs fail.</summary>
    public int FailuresLeft { get; set; }

    /// <summary>Gets or sets what <see cref="AcceptIdempotentWidgetsCommand"/> answers with in place of a 202.</summary>
    public StatusCodeResult? Answer { get; set; }

    /// <summary>Records a unit of work save.</summary>
    public void Save()
    {
        Interlocked.Increment(ref this._saves);
    }

    /// <summary>Records a handler run, failing it while <see cref="FailuresLeft"/> says to.</summary>
    /// <returns>The number of the widget the run made, from one.</returns>
    public int Handle()
    {
        Interlocked.Increment(ref this._attempts);

        if (this.FailuresLeft > 0)
        {
            this.FailuresLeft--;
            throw new InvalidOperationException("The widget could not be made.");
        }

        return Interlocked.Increment(ref this._handled);
    }
}

/// <summary>A widget an idempotent operation answers with.</summary>
public partial class IdempotentWidgetApiResource : ApiResource
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>Gets a widget: the self link of <see cref="IdempotentWidgetApiResource"/>.</summary>
[AllowAnonymous]
[SelfLink(typeof(IdempotentWidgetApiResource), "/idempotency/widgets/{Id}")]
public partial class GetIdempotentWidgetQuery : IQuery<IdempotentWidgetApiResource>
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Handles the query.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The widget.</returns>
    public static Task<IdempotentWidgetApiResource> HandleAsync(GetIdempotentWidgetQuery query)
    {
        return Task.FromResult(new IdempotentWidgetApiResource { Id = query.Id });
    }
}

/// <summary>Makes a widget, answering with it and a header.</summary>
[RootLink("/idempotency/widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.SaveRefused)]
public partial class CreateIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the owner, which the caller's auth context fills.</summary>
    [FromAuthContext]
    public string? OwnerId { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentWidgetCommand command, IdempotencyProbe probe)
    {
        var widget = new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name };

        return Task.FromResult(OkResult.For(widget, new Dictionary<string, StringValues> { ["X-Widget-Version"] = "3" }));
    }
}

/// <summary>Makes a widget, answering with a 201.</summary>
[RootLink("/idempotency/created-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.SaveRefused)]
public partial class CreateIdempotentCreatedWidgetCommand : ICommand<CreatedResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<CreatedResult<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentCreatedWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(new CreatedResult<IdempotentWidgetApiResource>(
            new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Archives widgets, answering with nothing.</summary>
[RootLink("/idempotency/widgets/archive")]
[HttpPost]
[RetryOn(RetryOnAttribute.SaveRefused)]
public partial class ArchiveIdempotentWidgetsCommand : ICommand
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(ArchiveIdempotentWidgetsCommand command, IdempotencyProbe probe)
    {
        probe.Handle();
        return Task.CompletedTask;
    }
}

/// <summary>Accepts widgets for later, answering with a bare 202.</summary>
[RootLink("/idempotency/widgets/accept")]
[HttpPost]
[RetryOn(RetryOnAttribute.SaveRefused)]
public partial class AcceptIdempotentWidgetsCommand : ICommand<StatusCodeResult>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>A 202.</returns>
    public static Task<StatusCodeResult> HandleAsync(AcceptIdempotentWidgetsCommand command, IdempotencyProbe probe)
    {
        probe.Handle();
        return Task.FromResult(probe.Answer ?? StatusCodeResult.Accepted.Instance);
    }
}

/// <summary>Makes a widget, answering with a resource event.</summary>
[RootLink("/idempotency/widget-events")]
[HttpPost]
[RetryOn(RetryOnAttribute.SaveRefused)]
public partial class CreateIdempotentWidgetEventCommand : ICommand<ResourceEventResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<ResourceEventResult<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentWidgetEventCommand command, IdempotencyProbe probe)
    {
        var widget = new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle() };

        return Task.FromResult(new ResourceEventResult<IdempotentWidgetApiResource>(ChangeType.Created, "widget.created", widget.Id, widget));
    }
}

/// <summary>A bodyless 207, a status <see cref="StatusCodeResult"/> has no shared instance of.</summary>
public sealed class MultiStatusResult() : StatusCodeResult(207);
