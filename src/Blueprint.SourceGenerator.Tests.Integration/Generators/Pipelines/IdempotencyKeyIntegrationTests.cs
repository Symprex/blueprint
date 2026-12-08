using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Auditing;
using Blueprint.Authorization;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tenancy;
using Blueprint.Testing;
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
/// <c>Idempotent-Replayed: true</c> added (ADR 0003).
/// </summary>
public partial class IdempotencyKeyIntegrationTests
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
    public async Task Over_http_a_key_sent_as_the_IETF_drafts_quoted_string_is_the_same_key_as_its_bare_value()
    {
        // draft-ietf-httpapi-idempotency-key-header makes the header a Structured Field String, which is quoted on the wire;
        // most clients send the bare value. Both are one key.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, _, _) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "\"key-1\"");
        var (repeatStatus, _, repeat) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        firstStatus.Should().Be(200);
        repeatStatus.Should().Be(200);
        probe.Handled.Should().Be(1, "the quoted key and the bare key are the same key");
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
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

    public static TheoryData<string, Func<string, IOperation>> WrappedWidgets => new()
    {
        { "an OkResult", static key => Widget(key) },
        { "a CreatedResult", static key => new CreateIdempotentCreatedWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key), Name = "first" } },
        { "an AcceptedResult", static key => new AcceptIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key) } },
        { "a union's AcceptedResult member", static key => new AcceptIdempotentWidgetOrOkCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key) } },
    };

    [Theory]
    [MemberData(nameof(WrappedWidgets))]
    public async Task Wrapped_content_is_linked_on_the_first_run_and_again_on_replay(string wrapper, Func<string, IOperation> operation)
    {
        // Symprex/blueprint#262: the link step used to link only an OkResult's content, so a [Link] declared for a resource
        // returned in a CreatedResult or an AcceptedResult, alone or as a union's member, was never added.
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var first = await SendAsync(provider, app, operation("key-1"), baseUri: "https://first.example.test/");
        var replay = await SendAsync(provider, app, operation("key-1"), baseUri: "https://second.example.test/");

        first.Result.Unwrap<IdempotentWidgetApiResource>().Links.Should().ContainKey("self", wrapper)
            .WhoseValue.Href.Should().Be("https://first.example.test/idempotency/widgets/widget-1");
        replay.Result.Unwrap<IdempotentWidgetApiResource>().Links.Should().ContainKey("self", wrapper)
            .WhoseValue.Href.Should().Be("https://second.example.test/idempotency/widgets/widget-1");
        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Fact]
    public async Task A_replay_restores_each_value_of_a_header_the_result_set_more_than_once()
    {
        // A record used to join a header's values into one, so two Set-Cookie values came back as one cookie, the second
        // read as the first's attributes.
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"));
        var replay = await SendAsync(provider, app, Widget("key-1"));

        var ok = replay.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Subject;
        ok.Headers["Set-Cookie"].ToArray().Should().Equal("theme=dark; Path=/", "region=eu; Path=/");
        ok.Headers["X-Widget-Version"].ToArray().Should().Equal("3");
        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
    }

    [Fact]
    public async Task The_record_holds_the_status_headers_content_before_its_links_the_request_hash_and_a_days_expiry()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

        await using var provider = BuildProvider(services => services.AddSingleton<TimeProvider>(new FixedTimeProvider(now)));
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "first", OwnerId = "owner-1" });

        var record = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Subject;
        record.Id.Should().Be("Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateIdempotentWidgetCommand/user-1/key-1");
        record.StatusCode.Should().Be(200);
        record.Headers.Should().BeEquivalentTo(
            new Dictionary<string, string[]> { ["X-Widget-Version"] = ["3"], ["Set-Cookie"] = ["theme=dark; Path=/", "region=eu; Path=/"] },
            static options => options.WithStrictOrdering());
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
    public async Task Two_operations_with_one_name_sharing_a_store_do_not_share_a_key()
    {
        // One app cannot have two operations of one name (BP009), but two apps can share a store, as can a gateway and the
        // operation it exposes under that operation's name. A key used to be scoped by the operation's name, so the second
        // operation was answered with the first one's record, its own handler never run. The second app's operation is
        // stood in for here by another operation given the first one's name.
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        app.FindOperation(typeof(CreateRequiredKeyWidgetCommand)).Name = app.FindOperation(typeof(CreateIdempotentWidgetCommand)).Name;

        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "same", OwnerId = "owner-1" });
        var second = await SendAsync(provider, app, new CreateRequiredKeyWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "same" });

        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);
        second.Context.HttpContext!.Response.Headers.ContainsKey("Idempotent-Replayed").Should().BeFalse();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Select(static r => r.Id).Should().BeEquivalentTo(
            "Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateIdempotentWidgetCommand/user-1/key-1",
            "Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateRequiredKeyWidgetCommand/user-1/key-1");
    }

    [Fact]
    public async Task Requests_that_differ_only_in_their_key_or_auth_context_hash_the_same_and_any_other_difference_does_not()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "first", OwnerId = "owner-1" });
        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-2"), Name = "first", OwnerId = "owner-2" });
        await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-3"), Name = "second", OwnerId = "owner-1" });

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

        await SendAsync(provider, app, new CreateIdempotentCreatedWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });
        var replay = await SendAsync(provider, app, new CreateIdempotentCreatedWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });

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

        await SendAsync(provider, app, new ArchiveIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });
        var replay = await SendAsync(provider, app, new ArchiveIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });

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

        await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });
        var replay = await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });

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

        await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });
        var replay = await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });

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
            .Should().BeEquivalentTo("Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateIdempotentWidgetCommand/user-1/key-1", "Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateIdempotentWidgetCommand/user-2/key-1");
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
        records.Find("tenant-a", "Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateIdempotentWidgetCommand/user-1/key-1").Should().NotBeNull();
        records.Find("tenant-b", "Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreateIdempotentWidgetCommand/user-1/key-1").Should().NotBeNull();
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

    [Fact]
    public async Task A_changed_request_sent_with_a_used_key_is_refused_with_a_422_and_the_handler_does_not_run_again()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"));
        var changed = await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "second" });

        changed.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(422);
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(1);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Which.RequestHash
            .Should().Be(Sha256Hex("""{"Name":"first"}"""), "the refused request leaves the first answer's record as it was");
    }

    [Fact]
    public async Task Over_http_a_changed_request_with_a_used_key_gets_a_422_problem()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1");
        var (status, body, _) = await PostAsync(host, "api/idempotency/widgets", """{"name":"changed"}""", key: "key-1");

        status.Should().Be(422);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(422);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_reused", "problem types are snake_case codes");
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public async Task Over_http_a_request_with_no_key_runs_as_it_would_without_the_store()
    {
        // The key is optional by default (#213): a client that has never heard of it keeps working.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (first, _, firstHeaders) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: null);
        var (second, _, _) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: null);

        first.Should().Be(200);
        second.Should().Be(200);
        firstHeaders.Contains("Idempotent-Replayed").Should().BeFalse();
        probe.Handled.Should().Be(2, "with no key there is nothing to replay");
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task Over_http_a_request_with_no_key_to_an_operation_that_requires_one_gets_a_400_problem_and_the_handler_does_not_run()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (status, body, _) = await PostAsync(host, "api/idempotency/required-widgets", """{"name":"first"}""", key: null);

        status.Should().Be(400);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_invalid", "problem types are snake_case codes");
        probe.Attempts.Should().Be(0);
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_without_a_key_runs_its_handler_and_records_nothing()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var answered = await SendAsync(provider, app, new CreateIdempotentWidgetCommand { Name = "first" });

        answered.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_that_requires_its_key_refuses_a_request_without_one_with_a_400_before_the_handler_runs()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, new CreateRequiredKeyWidgetCommand { Name = "first" });

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400);
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forwarded_key_marked_required_refuses_a_request_without_one_with_a_400_before_anything_is_forwarded()
    {
        // As AdminPortal's hand-written forwards: the forward stores nothing, but refuses what its downstream operation would.
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, new Http.ForwardedRequiredKeyWidgetCommand { Name = "first" });

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400, "the handler, which would forward, does not run");
    }

    [Fact]
    public async Task A_forwarded_key_in_an_app_that_requires_idempotency_keys_refuses_a_request_without_one_with_a_400()
    {
        await using var appServices = new ServiceCollection().AddLogging()
            .AddIntegrationTestBlueprintApi(static builder => builder.RequireIdempotencyKeys())
            .BuildServiceProvider();
        var app = appServices.GetRequiredService<IntegrationTestBlueprintApp>();
        await using var provider = BuildProvider();

        var refused = await SendAsync(provider, app, new Http.ForwardedIdempotentWidgetCommand { Name = "first" });

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400);
    }

    [Fact]
    public async Task An_app_that_requires_idempotency_keys_refuses_a_request_without_one_with_a_400()
    {
        // The app-wide choice, as AdminPortal makes it, where the client is under the same control as the API.
        await using var appServices = new ServiceCollection().AddLogging()
            .AddIntegrationTestBlueprintApi(static builder => builder.RequireIdempotencyKeys())
            .BuildServiceProvider();
        var app = appServices.GetRequiredService<IntegrationTestBlueprintApp>();
        await using var provider = BuildProvider();

        var refused = await SendAsync(provider, app, new CreateIdempotentWidgetCommand { Name = "first" });

        app.FindOperation(typeof(CreateIdempotentWidgetCommand)).IdempotencyKeyForced.Should().BeTrue();
        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400);
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_key_of_255_characters_is_recorded()
    {
        // One of 256 cannot be made in process; over HTTP it is the idempotency 400 (IdempotencyKeyIntegrationTests.ValueType).
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var accepted = await SendAsync(provider, app, Widget(new string('k', 255)));

        accepted.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    [Theory]
    [InlineData(1439)]
    [InlineData(1440)]
    [InlineData(1441)]
    public async Task A_record_refuses_a_changed_request_until_its_expiry_and_is_treated_as_absent_from_it(int minutesLater)
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));

        await using var provider = BuildProvider(services => services.AddSingleton<TimeProvider>(time));
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"));
        time.Advance(TimeSpan.FromMinutes(minutesLater));

        // A changed request would be refused with a 422 were the record still live.
        var later = await SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "second" });

        if (minutesLater >= 1440)
        {
            later.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Name.Should().Be("second");
            provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(2);
        }
        else
        {
            later.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
                .Which.HttpStatus.Should().Be(422);
            provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        }
    }

    [Fact]
    public async Task An_expired_record_of_the_same_request_is_not_replayed_and_the_handler_runs_again()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));

        await using var provider = BuildProvider(services => services.AddSingleton<TimeProvider>(time));
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"));
        time.Advance(TimeSpan.FromHours(24));
        var again = await SendAsync(provider, app, Widget("key-1"));

        again.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-2");
        again.Context.HttpContext!.Response.Headers.ContainsKey("Idempotent-Replayed").Should().BeFalse();
    }

    [Fact]
    public async Task A_rerun_after_a_clash_that_finds_a_record_of_a_different_request_is_refused_with_a_422()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();

        // Another request commits the key between this one's lookup and its save: the save clashes, and the rerun looks again.
        probe.OnHandle = () =>
        {
            probe.OnHandle = null;
            SendAsync(provider, app, new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "another" }).GetAwaiter().GetResult();
        };

        var rerun = await SendAsync(provider, app, Widget("key-1"));

        rerun.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(422);
        probe.Handled.Should().Be(2, "the other request and the first attempt ran the handler; the rerun did not");
    }

    [Fact]
    public async Task A_clash_with_a_concurrent_winner_of_the_same_request_is_rerun_once_and_replays_the_winners_result()
    {
        var logged = new List<string>();

        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        OperationResult? winner = null;

        // The winner commits the key between the loser's lookup and its save, so the loser's save clashes.
        probe.OnHandle = () =>
        {
            probe.OnHandle = null;
            winner = SendAsync(provider, app, Widget("key-1")).GetAwaiter().GetResult().Result;
        };

        var loser = await SendAsync(provider, app, Widget("key-1"), loggerFactory: new RecordingLoggerFactory(logged));

        winner.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1");
        loser.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Which.Content.Id.Should().Be("widget-1", "the rerun answers with the winner's result, not the loser's own (widget-2)");
        loser.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        probe.Handled.Should().Be(2, "the winner and the loser's first attempt ran the handler; the rerun did not");
        probe.Saves.Should().Be(1, "the loser's save was refused before its change was committed");
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Which.Content.Should().Contain("widget-1");
        logged.Count(static message => message.Contains("rerunning it in a fresh scope", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task Over_http_two_concurrent_requests_with_the_same_key_both_get_one_result_and_the_loser_replays_it()
    {
        var probe = new IdempotencyProbe();
        using var barrier = new Barrier(2);
        var arrived = 0;

        // Both requests hold at the handler until the other has looked up the key and found nothing, so both then save.
        probe.OnHandle = () =>
        {
            if (Interlocked.Increment(ref arrived) <= 2)
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            }
        };

        await using var host = await StartHostAsync(probe);

        var results = await Task.WhenAll(
            PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1"),
            PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1"));

        host.ServerErrors.Should().BeEmpty();
        results.Select(static r => r.Status).Should().Equal(200, 200);
        results[1].Body.Should().Be(results[0].Body);
        results.Count(static r => r.Headers.Contains("Idempotent-Replayed")).Should().Be(1, "only the request whose save clashed is a replay");
        probe.Handled.Should().Be(2, "both requests ran the handler once; the loser's rerun replayed");
        probe.Saves.Should().Be(1, "exactly one request's change was committed");

        var (_, laterBody, later) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key-1");
        later.GetValues("Idempotent-Replayed").Should().Equal("true");
        laterBody.Should().Be(results[0].Body);
        probe.Handled.Should().Be(2);
    }

    [Fact]
    public async Task A_repeat_of_an_operation_with_a_cancellation_token_property_is_replayed_rather_than_refused_as_changed()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentCancellableWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "first" });
        var replay = await SendAsync(provider, app, new CreateIdempotentCancellableWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "first", Cancelled = new CancellationTokenSource().Token });

        replay.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Fact]
    public async Task A_status_code_result_of_400_or_above_is_not_recorded_so_a_retry_runs_the_handler_again()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        probe.Answer = StatusCodeResult.ServiceUnavailable.Instance;

        var first = await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });
        probe.Answer = null;
        var retry = await SendAsync(provider, app, new AcceptIdempotentWidgetsCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") });

        first.Result.Should().BeSameAs(StatusCodeResult.ServiceUnavailable.Instance);
        retry.Result.Should().BeSameAs(StatusCodeResult.Accepted.Instance);
        probe.Handled.Should().Be(2);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Which.StatusCode.Should().Be(202);
    }

    [Fact]
    public async Task A_replay_is_not_audited_again_and_the_request_its_answer_came_from_is_audited_once()
    {
        // The audit call used to sit after the handler, so a replay, returning before it, was never audited. Once the audit
        // sink became a completion observer, it was told of every successful result, a replayed one included.
        var log = new AuditLog();
        var commits = new CommitRecordingObserver();
        await using var provider = BuildProvider(services =>
        {
            services.AddSingleton(log);
            services.AddSingleton<IAuditSink, TestAuditSink>();
            services.AddSingleton<IOperationCompletionObserver>(commits);
            AuditSinkCompletionObserver.Register(services);
        });
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, Widget("key-1"));
        var replay = await SendAsync(provider, app, Widget("key-1"));

        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        log.RecordCallCount.Should().Be(1, "only the request that ran its handler is audited");
        log.Records[0].OperationType.Should().Be<CreateIdempotentWidgetCommand>();
        commits.IsCommitted.Should().Equal([true, false], "a replay commits nothing: its answer was committed by the request it came from");
    }

    private static CreateIdempotentWidgetCommand Widget(string key)
    {
        return new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key), Name = "first" };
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
        string? key)
    {
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, path)
        {
            Content = new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json"),
        };

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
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

    /// <summary>Records whether each execution it is told of was committed, in order.</summary>
    private sealed class CommitRecordingObserver : IOperationCompletionObserver
    {
        public List<bool> IsCommitted { get; } = [];

        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            return true;
        }

        public ValueTask OnCompletedAsync(OperationCompletion completion)
        {
            this.IsCommitted.Add(completion.IsCommitted);
            return default;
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

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by)
        {
            this._now += by;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return this._now;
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

    /// <summary>Gets or sets what runs in the middle of a handler run, before it answers.</summary>
    public Action? OnHandle { get; set; }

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
        this.OnHandle?.Invoke();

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

/// <summary>
/// Makes a widget, answering with it and a header. It declares no <c>[RetryOn]</c>: the key brings the rerun that answers a
/// concurrent duplicate with the winner's result.
/// </summary>
[RootLink("/idempotency/widgets")]
[HttpPost]
public partial class CreateIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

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

        return Task.FromResult(OkResult.For(widget, new Dictionary<string, StringValues> { ["X-Widget-Version"] = "3", ["Set-Cookie"] = new StringValues(["theme=dark; Path=/", "region=eu; Path=/"]) }));
    }
}

/// <summary>Makes a widget, refusing a request without a key.</summary>
[RootLink("/idempotency/required-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateRequiredKeyWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key, which a request must send.</summary>
    [IdempotencyKey(Required = true)]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateRequiredKeyWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget, answering with a 201.</summary>
[RootLink("/idempotency/created-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateIdempotentCreatedWidgetCommand : ICommand<CreatedResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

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

/// <summary>Accepts a widget for later, answering with it in a 202.</summary>
[RootLink("/idempotency/accepted-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class AcceptIdempotentWidgetCommand : ICommand<AcceptedResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget, accepted.</returns>
    public static Task<AcceptedResult<IdempotentWidgetApiResource>> HandleAsync(AcceptIdempotentWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(new AcceptedResult<IdempotentWidgetApiResource>(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle() }));
    }
}

/// <summary>Accepts a widget for later, answering with it as the accepted member of a union.</summary>
[RootLink("/idempotency/accepted-or-ok-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class AcceptIdempotentWidgetOrOkCommand : ICommand<Results<OkResult<IdempotentWidgetApiResource>, AcceptedResult<IdempotentWidgetApiResource>>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget, accepted.</returns>
    public static Task<Results<OkResult<IdempotentWidgetApiResource>, AcceptedResult<IdempotentWidgetApiResource>>> HandleAsync(
        AcceptIdempotentWidgetOrOkCommand command,
        IdempotencyProbe probe)
    {
        return Task.FromResult<Results<OkResult<IdempotentWidgetApiResource>, AcceptedResult<IdempotentWidgetApiResource>>>(
            new AcceptedResult<IdempotentWidgetApiResource>(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle() }));
    }
}

/// <summary>Archives widgets, answering with nothing.</summary>
[RootLink("/idempotency/widgets/archive")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class ArchiveIdempotentWidgetsCommand : ICommand
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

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
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class AcceptIdempotentWidgetsCommand : ICommand<StatusCodeResult>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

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

/// <summary>A bodyless 207, a status <see cref="StatusCodeResult"/> has no shared instance of.</summary>
public sealed class MultiStatusResult() : StatusCodeResult(207);

/// <summary>Makes a widget, with a cancellation token the runtime fills.</summary>
[RootLink("/idempotency/cancellable-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateIdempotentCancellableWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the token the runtime fills, which says nothing of what the request asked for.</summary>
    public CancellationToken Cancelled { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentCancellableWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}
