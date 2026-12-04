using System.Text.Json;
using System.Text.Json.Serialization;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Testing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #250: a key declared as an <see cref="IdempotencyKey"/> is stored and replayed as a string key is, and a header
/// that is not a key is answered with the same <c>idempotency_key_invalid</c> 400, never a binding failure.
/// </summary>
public partial class IdempotencyKeyIntegrationTests
{
    [Fact]
    public async Task Over_http_a_repeat_with_the_same_IdempotencyKey_bare_or_quoted_gets_the_first_answer_and_the_handler_runs_once()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, firstBody, first) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: "key-1");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: "\"key-1\"");

        host.ServerErrors.Should().BeEmpty();
        probe.Handled.Should().Be(1, "the repeat is answered from the record, not by the handler");
        firstStatus.Should().Be(200);
        first.Contains("Idempotent-Replayed").Should().BeFalse();
        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");
        repeatBody.Should().Be(firstBody);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(300)]
    public async Task Over_http_an_IdempotencyKey_header_too_long_to_be_a_key_gets_the_idempotency_400_problem_not_a_binding_failure(int length)
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (status, body, _) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: new string('k', length));

        status.Should().Be(400);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_invalid");
        problem.RootElement.GetProperty("detail").GetString().Should().Contain($"{length} characters").And.Contain("at most 255");
        probe.Attempts.Should().Be(0);
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task Over_http_a_tab_in_the_key_is_refused_for_an_IdempotencyKey_and_still_accepted_for_a_string_key()
    {
        // A string key keeps 3.4.0's rules, any characters; the value type allows only a Structured Field String's.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (keyedStatus, keyedBody, _) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: "key\t1");
        var (stringStatus, _, _) = await PostAsync(host, "api/idempotency/widgets", """{"name":"first"}""", key: "key\t1");

        keyedStatus.Should().Be(400);
        using var problem = JsonDocument.Parse(keyedBody);
        problem.RootElement.GetProperty("type").GetString().Should().Be("idempotency_key_invalid");
        stringStatus.Should().Be(200);
        probe.Handled.Should().Be(1);
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task Over_http_a_key_with_spaces_at_its_ends_written_by_ToHeaderValue_stays_a_different_key_from_the_one_without()
    {
        // HTTP drops spaces at either end of a header value, so a key written bare with them would arrive as the key
        // without them, and be answered with that key's record.
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, _, _) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: IdempotencyKey.Parse("key").ToHeaderValue());
        var (spacedStatus, _, spaced) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: IdempotencyKey.Parse("\" key \"").ToHeaderValue());

        host.ServerErrors.Should().BeEmpty();
        firstStatus.Should().Be(200);
        spacedStatus.Should().Be(200);
        spaced.Contains("Idempotent-Replayed").Should().BeFalse();
        probe.Handled.Should().Be(2, "' key ' and 'key' are two keys");
    }

    [Fact]
    public async Task Over_http_a_request_with_no_IdempotencyKey_runs_as_it_would_without_the_store()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, _, _) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: null);
        var (secondStatus, _, second) = await PostAsync(host, "api/idempotency/keyed-widgets", """{"name":"first"}""", key: string.Empty);

        firstStatus.Should().Be(200);
        secondStatus.Should().Be(200);
        second.Contains("Idempotent-Replayed").Should().BeFalse();
        probe.Handled.Should().Be(2, "with no key there is nothing to replay");
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task An_IdempotencyKey_set_in_process_is_recorded_under_its_value_and_a_repeat_is_replayed()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var first = await SendAsync(provider, app, KeyedWidget("key-1"));
        var repeat = await SendAsync(provider, app, KeyedWidget("\"key-1\""));

        first.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        repeat.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        repeat.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle()
            .Which.Id.Should().EndWith("/user-1/key-1");
    }

    [Fact]
    public async Task A_changed_request_with_a_used_IdempotencyKey_is_refused_with_a_422()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, KeyedWidget("key-1"));
        var changed = await SendAsync(provider, app, KeyedWidget("key-1", name: "second"));

        changed.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(422);
    }

    [Fact]
    public async Task A_required_IdempotencyKey_refuses_a_request_without_one_with_a_400_before_the_handler_runs()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, new CreateRequiredKeyedWidgetCommand { Name = "first" });

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400);
        provider.GetRequiredService<IdempotencyProbe>().Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_forwarded_IdempotencyKey_marked_required_refuses_a_request_without_one_with_a_400_and_accepts_one_with_it()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var refused = await SendAsync(provider, app, new ForwardedRequiredKeyedWidgetCommand { Name = "first" });
        var forwarded = await SendAsync(provider, app, new ForwardedRequiredKeyedWidgetCommand { IdempotencyKey = IdempotencyKey.Parse("key-1"), Name = "first" });

        refused.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(400, "the handler, which would forward, does not run");
        forwarded.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>();
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().BeEmpty("a forwarded key stores nothing");
    }

    [Fact]
    public void An_operation_with_an_IdempotencyKey_round_trips_through_a_source_generated_serializer_context_as_a_plain_string()
    {
        var command = KeyedWidget("key-1");

        var json = JsonSerializer.Serialize(command, KeyedWidgetJsonContext.Default.CreateKeyedWidgetCommand);

        using (var document = JsonDocument.Parse(json))
        {
            document.RootElement.GetProperty("IdempotencyKey").GetString().Should().Be("key-1");
        }

        JsonSerializer.Deserialize(json, KeyedWidgetJsonContext.Default.CreateKeyedWidgetCommand)!.IdempotencyKey.Should().Be(command.IdempotencyKey);

        var invalid = () => JsonSerializer.Deserialize("""{"IdempotencyKey":"   ","Name":"first"}""", KeyedWidgetJsonContext.Default.CreateKeyedWidgetCommand);
        invalid.Should().Throw<JsonException>("a string that is not a key fails the read");
    }

    private static CreateKeyedWidgetCommand KeyedWidget(string key, string name = "first")
    {
        return new CreateKeyedWidgetCommand { IdempotencyKey = IdempotencyKey.Parse(key), Name = name };
    }
}

/// <summary>Makes a widget, with its idempotency key declared as the <see cref="IdempotencyKey"/> value type (#250).</summary>
[RootLink("/idempotency/keyed-widgets")]
[HttpPost]
public partial class CreateKeyedWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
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
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateKeyedWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>Makes a widget, refusing a request without its <see cref="IdempotencyKey"/>.</summary>
[RootLink("/idempotency/required-keyed-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateRequiredKeyedWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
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
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreateRequiredKeyedWidgetCommand command, IdempotencyProbe probe)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name }));
    }
}

/// <summary>A hand-written forward of a widget, its required <see cref="IdempotencyKey"/> sent on rather than stored.</summary>
[RootLink("/idempotency/forwarded-keyed-widgets")]
[HttpPost]
public partial class ForwardedRequiredKeyedWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key, which the forward sends on.</summary>
    [IdempotencyKey(Forwarded = true, Required = true)]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(ForwardedRequiredKeyedWidgetCommand command)
    {
        return Task.FromResult(OkResult.For(new IdempotentWidgetApiResource { Id = "forwarded", Name = command.Name }));
    }
}

/// <summary>A source-generated serializer context that writes and reads a command with an <see cref="IdempotencyKey"/>.</summary>
[JsonSerializable(typeof(CreateKeyedWidgetCommand))]
internal sealed partial class KeyedWidgetJsonContext : JsonSerializerContext;
