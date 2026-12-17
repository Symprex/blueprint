using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #213: an operation with an <c>[IdempotencyKey]</c> that answers with a resource event its handler gave the data of
/// has a repeat answered from the record of the event: its event id, change type, resource id, metadata and data as they
/// were, never its <c>SecureData</c>, and never the resource loaded again. A legacy <c>ResourceEvent</c> is refused (BPP012).
/// </summary>
public partial class IdempotencyKeyIntegrationTests
{
    private const string Secret = "s3cr3t-never-stored";

    [Fact]
    public async Task Over_http_a_created_resource_event_is_replayed_as_a_201_with_its_location_and_the_handler_runs_once()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, firstBody, first) = await PostAsync(host, "api/idempotency/event-widgets", """{"name":"made"}""", key: "key-1");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/idempotency/event-widgets", """{"name":"made"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        probe.Handled.Should().Be(1, "the repeat is answered from the record, not by the handler");

        firstStatus.Should().Be(201);
        repeatStatus.Should().Be(201);
        first.Location.Should().NotBeNull();
        first.Location!.ToString().Should().EndWith("/idempotency/widgets/widget-1");
        repeat.Location.Should().Be(first.Location);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");

        using var firstEvent = JsonDocument.Parse(firstBody);
        using var repeatEvent = JsonDocument.Parse(repeatBody);

        foreach (var property in new[] { "eventId", "changeType", "resourceObject", "href" })
        {
            repeatEvent.RootElement.GetProperty(property).GetString().Should().Be(firstEvent.RootElement.GetProperty(property).GetString(), property);
        }

        repeatEvent.RootElement.GetProperty("data").GetProperty("Name").GetString().Should().Be("made");
        repeatEvent.RootElement.GetProperty("metadata").GetProperty("source").GetString().Should().Be("handler");

        // The first answer carried the event's secure data, as a resource event's envelope always has; the record never held it.
        firstBody.Should().Contain(Secret);
        repeatBody.Should().NotContain(Secret);
    }

    [Fact]
    public async Task Over_http_a_changed_request_with_a_key_a_resource_event_used_gets_a_422_and_the_handler_does_not_run_again()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        await PostAsync(host, "api/idempotency/event-widgets", """{"name":"made"}""", key: "key-1");
        var (status, body, _) = await PostAsync(host, "api/idempotency/event-widgets", """{"name":"changed"}""", key: "key-1");

        status.Should().Be(422);
        body.Should().Contain("idempotency_key_reused");
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public async Task A_resource_events_record_holds_its_event_and_content_but_never_its_secure_data()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });

        var record = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Subject;
        record.StatusCode.Should().Be(201);
        record.ResourceEvent.Should().NotBeNull();
        record.ResourceEvent!.Kind.Should().Be(IdempotencyResourceEventKind.ResourceEventResult);
        record.ResourceEvent.EventId.Should().Be("idempotentWidget.created");
        record.ResourceEvent.ChangeType.Should().Be(ChangeType.Created);
        record.ResourceEvent.ResourceId.Should().Be("widget-1");
        record.ResourceEvent.Metadata.Should().Contain("handler");
        record.ResourceEvent.ChangedValues.Should().Contain("old name");
        record.Content.Should().Contain("made");

        // The whole record, as a store writes it: the secret is in no member, and nothing is named for secure data.
        var json = JsonSerializer.Serialize(record);
        json.Should().NotContain(Secret);
        json.Should().NotContainEquivalentOf("secureData");
    }

    [Fact]
    public async Task A_resource_event_is_replayed_from_its_record_without_running_its_handler()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        var first = await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });
        var replay = await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });

        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");

        var replayed = replay.Result.Should().BeOfType<ResourceEventResult<IdempotentWidgetApiResource>>().Subject;
        replayed.EventId.Should().Be(((ResourceEventResult)first.Result).EventId);
        replayed.ResourceId.Should().Be("widget-1");
        ((IdempotentWidgetApiResource)replayed.Content).Name.Should().Be("made");
    }

    [Fact]
    public async Task A_replayed_resource_event_is_audited_once_by_the_first_answer_and_never_again()
    {
        // A resource event is what an app audits and what its clients invalidate their caches from. A replay made no
        // change, so it records no second audit; it answers the client with the same event id, change type and href.
        var audited = new List<string>();

        await using var provider = BuildProvider(services => services
            .AddSingleton<Blueprint.Auditing.IResourceEventAuditSink>(new RecordingResourceEventAuditSink(audited)));
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });
        var replay = await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });

        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        audited.Should().Equal("idempotentWidget.created");
    }

    [Fact]
    public async Task A_key_only_resource_event_is_replayed_with_its_change_type_and_ids()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new DeleteIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Id = "widget-9" });
        var replay = await SendAsync(provider, app, new DeleteIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Id = "widget-9" });

        var deleted = replay.Result.Should().BeOfType<KeyOnlyResourceEventResult>().Subject;
        deleted.ChangeType.Should().Be(ChangeType.Deleted);
        deleted.EventId.Should().Be("idempotentWidget.deleted");
        deleted.ResourceId.Should().Be("widget-9");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Fact]
    public async Task A_clash_at_a_resource_events_save_is_rerun_once_and_replays_the_winners_event_without_committing_the_losers_change()
    {
        await using var provider = BuildProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        int? winnerSaves = null;

        // The winner commits the key between the loser's lookup and the loser's save, so that save clashes.
        probe.OnHandle = () =>
        {
            probe.OnHandle = null;
            SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" }).GetAwaiter().GetResult();
            winnerSaves = probe.Saves;
        };

        var loser = await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), Name = "made" });

        loser.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        ((IdempotentWidgetApiResource)((ResourceEventResult)loser.Result).Content).Id
            .Should().Be("widget-1", "the rerun answers with the winner's event, not the loser's own (widget-2)");
        probe.Handled.Should().Be(2, "the winner and the loser's first attempt ran the handler; the rerun did not");
        winnerSaves.Should().BePositive();
        probe.Saves.Should().Be(winnerSaves, "the loser's change was refused with its record, and its replay saves nothing");
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    private sealed class RecordingResourceEventAuditSink(List<string> audited) : Blueprint.Auditing.IResourceEventAuditSink
    {
        public Task RecordAsync(string eventId, string resourceId, OperationResult handlerResult, ApiOperationContext context, CancellationToken cancellationToken)
        {
            audited.Add(eventId);
            return Task.CompletedTask;
        }
    }
}

/// <summary>Makes a widget, answering with a resource event that carries it, its metadata and secure data.</summary>
[RootLink("/idempotency/event-widgets")]
[HttpPost]
public partial class CreateIdempotentEventWidgetCommand : ICommand<ResourceEventResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<ResourceEventResult<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentEventWidgetCommand command, IdempotencyProbe probe)
    {
        var id = "widget-" + probe.Handle();

        return Task.FromResult(new ResourceEventResult<IdempotentWidgetApiResource>(ChangeType.Created, "idempotentWidget.created", id, new IdempotentWidgetApiResource { Id = id, Name = command.Name })
            .WithMetadata("source", "handler")
            .WithChangedValue("Name", "old name")
            .WithSecureData("token", "s3cr3t-never-stored"));
    }
}

/// <summary>Deletes a widget, answering with its key only.</summary>
[RootLink("/idempotency/widgets/{Id}/delete")]
[HttpPost]
public partial class DeleteIdempotentWidgetCommand : ICommand<KeyOnlyResourceEventResult>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<KeyOnlyResourceEventResult> HandleAsync(DeleteIdempotentWidgetCommand command, IdempotencyProbe probe)
    {
        probe.Handle();

        return Task.FromResult(new KeyOnlyResourceEventResult(ChangeType.Deleted, "idempotentWidget.deleted", command.Id));
    }
}
