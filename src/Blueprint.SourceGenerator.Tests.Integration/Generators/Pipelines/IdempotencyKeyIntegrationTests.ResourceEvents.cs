using System.Text.Json;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Testing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #213: an operation with an <c>[IdempotencyKey]</c> that answers with a resource event has a repeat answered from
/// the record of the event: its event id, change type, resource id, metadata and data or self query, never its
/// <c>SecureData</c>. A self-queried event's record is added before the self query's save, so it commits with the change, and
/// a replay runs the self query again for the data, links and <c>Location</c> made for the request it answers.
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
    public async Task Over_http_a_self_queried_created_event_is_replayed_as_a_201_with_its_location_and_its_data_queried_again()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, firstBody, first) = await PostAsync(host, "api/idempotency/deferred-widgets", """{"name":"made"}""", key: "key-1");
        probe.QueriedName = "renamed since";
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/idempotency/deferred-widgets", """{"name":"made"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        probe.Handled.Should().Be(1);
        firstStatus.Should().Be(201);
        repeatStatus.Should().Be(201);
        first.Location!.ToString().Should().EndWith("/idempotency/widgets/widget-1");
        repeat.Location.Should().Be(first.Location);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");

        using var firstEvent = JsonDocument.Parse(firstBody);
        using var repeatEvent = JsonDocument.Parse(repeatBody);
        firstEvent.RootElement.GetProperty("data").GetProperty("Name").GetString().Should().Be("queried");
        repeatEvent.RootElement.GetProperty("data").GetProperty("Name").GetString().Should().Be("renamed since", "the self query is run again, for the resource as it is now");
        repeatEvent.RootElement.GetProperty("eventId").GetString().Should().Be(firstEvent.RootElement.GetProperty("eventId").GetString());
        repeatBody.Should().NotContain(Secret);
    }

    [Fact]
    public async Task Over_http_a_legacy_resource_event_is_replayed_as_the_200_event_it_was_with_its_href_and_data()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        var (firstStatus, firstBody, _) = await PostAsync(host, "api/idempotency/legacy-widgets", """{"name":"made"}""", key: "key-1");
        var (repeatStatus, repeatBody, repeat) = await PostAsync(host, "api/idempotency/legacy-widgets", """{"name":"made"}""", key: "key-1");

        host.ServerErrors.Should().BeEmpty();
        probe.Handled.Should().Be(1);

        // Legacy answered a resource event as a 200 with the event and no Location, whatever its change type.
        firstStatus.Should().Be(200);
        repeatStatus.Should().Be(200);
        repeat.GetValues("Idempotent-Replayed").Should().Equal("true");

        using var firstEvent = JsonDocument.Parse(firstBody);
        using var repeatEvent = JsonDocument.Parse(repeatBody);

        // Written as the app writes the event itself, which this host's serializer context leaves Pascal-cased.
        foreach (var property in new[] { "EventId", "ChangeType", "ResourceObject", "Href" })
        {
            repeatEvent.RootElement.GetProperty(property).ToString().Should().Be(firstEvent.RootElement.GetProperty(property).ToString(), property);
        }

        repeatEvent.RootElement.GetProperty("Href").GetString().Should().EndWith("/idempotency/widgets/widget-1");
        repeatEvent.RootElement.GetProperty("Data").GetProperty("Id").GetString().Should().Be("widget-1");
        repeatEvent.RootElement.GetProperty("Data").GetProperty("Name").GetString().Should().Be("queried");
        repeatEvent.RootElement.GetProperty("Data").GetProperty("$links").GetProperty("self").GetProperty("Href").GetString().Should().EndWith("/idempotency/widgets/widget-1");
        repeatEvent.RootElement.GetProperty("Metadata").GetProperty("source").GetString().Should().Be("handler");
        repeatEvent.RootElement.GetProperty("Metadata").GetProperty("IpAddress").GetString().Should().NotBeNullOrEmpty("the replay's own request is stamped on it");
        firstBody.Should().Contain(Secret);
        repeatBody.Should().NotContain(Secret);
    }

    [Fact]
    public async Task Over_http_a_changed_request_with_a_key_a_resource_event_used_gets_a_422_and_the_handler_does_not_run_again()
    {
        var probe = new IdempotencyProbe();

        await using var host = await StartHostAsync(probe);

        await PostAsync(host, "api/idempotency/deferred-widgets", """{"name":"made"}""", key: "key-1");
        var (status, body, _) = await PostAsync(host, "api/idempotency/deferred-widgets", """{"name":"changed"}""", key: "key-1");

        status.Should().Be(422);
        body.Should().Contain("idempotency_key_reused");
        probe.Handled.Should().Be(1);
    }

    [Fact]
    public async Task A_resource_events_record_holds_its_event_and_content_but_never_its_secure_data()
    {
        await using var provider = BuildEventProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new CreateIdempotentEventWidgetCommand { IdempotencyKey = "key-1", Name = "made" });

        var record = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Subject;
        record.StatusCode.Should().Be(201);
        record.ResourceEvent.Should().NotBeNull();
        record.ResourceEvent!.Kind.Should().Be(IdempotencyResourceEventKind.ResourceEventResult);
        record.ResourceEvent.EventId.Should().Be("idempotentWidget.created");
        record.ResourceEvent.ChangeType.Should().Be(ChangeType.Created);
        record.ResourceEvent.ResourceId.Should().Be("widget-1");
        record.ResourceEvent.SelfQueryOperation.Should().BeNull();
        record.ResourceEvent.SelfQuery.Should().BeNull();
        record.ResourceEvent.Metadata.Should().Contain("handler");
        record.ResourceEvent.ChangedValues.Should().Contain("old name");
        record.Content.Should().Contain("made");

        AssertHoldsNoSecureData(record);
    }

    [Theory]
    [InlineData(typeof(CreateIdempotentDeferredWidgetCommand), IdempotencyResourceEventKind.DeferredResourceEventResult, 201)]
    [InlineData(typeof(CreateIdempotentLegacyWidgetCommand), IdempotencyResourceEventKind.ResourceEvent, 200)]
    public async Task A_self_queried_events_record_holds_its_self_query_not_its_data_and_never_its_secure_data(Type commandType, IdempotencyResourceEventKind kind, int statusCode)
    {
        await using var provider = BuildEventProvider();
        var app = new IntegrationTestBlueprintApp();

        var command = (IIdempotentWidgetCommand)Activator.CreateInstance(commandType)!;
        command.IdempotencyKey = "key-1";
        command.Name = "made";

        await SendAsync(provider, app, command);

        var record = provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle().Subject;
        record.StatusCode.Should().Be(statusCode);
        record.Content.Should().BeNull("the data is the self query's, which runs after the record is added");
        record.ResourceEvent!.Kind.Should().Be(kind);
        record.ResourceEvent.ChangeType.Should().Be(ChangeType.Created);
        record.ResourceEvent.SelfQueryOperation.Should().Be(typeof(GetIdempotentQueriedWidgetQuery).FullName);

        using var selfQuery = JsonDocument.Parse(record.ResourceEvent.SelfQuery!);
        selfQuery.RootElement.GetProperty("Id").GetString().Should().Be("widget-1");

        AssertHoldsNoSecureData(record);
    }

    [Theory]
    [InlineData(typeof(CreateIdempotentDeferredWidgetCommand))]
    [InlineData(typeof(CreateIdempotentLegacyWidgetCommand))]
    public async Task A_self_queried_events_record_is_committed_by_the_save_before_its_self_query(Type commandType)
    {
        // The self query saves the unit of work first. A record added after it used to be written by a later save, apart from
        // the change, so a duplicate's change was committed before its record was refused.
        await using var provider = BuildEventProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();
        var records = provider.GetRequiredService<InMemoryIdempotencyRecords>();
        int? committedAtSelfQuery = null;
        int? savesAtSelfQuery = null;

        probe.OnQuery = () =>
        {
            committedAtSelfQuery = records.Committed.Count;
            savesAtSelfQuery = probe.Saves;
        };

        var command = (IIdempotentWidgetCommand)Activator.CreateInstance(commandType)!;
        command.IdempotencyKey = "key-1";
        command.Name = "made";

        await SendAsync(provider, app, command);

        savesAtSelfQuery.Should().Be(1, "the self query's save ran first");
        committedAtSelfQuery.Should().Be(1, "the record was written by that save, with the change");
    }

    [Theory]
    [InlineData(typeof(CreateIdempotentDeferredWidgetCommand))]
    [InlineData(typeof(CreateIdempotentLegacyWidgetCommand))]
    [InlineData(typeof(CreateIdempotentEventWidgetCommand))]
    public async Task A_resource_event_is_replayed_without_running_its_handler(Type commandType)
    {
        await using var provider = BuildEventProvider();
        var app = new IntegrationTestBlueprintApp();

        IIdempotentWidgetCommand Command()
        {
            var command = (IIdempotentWidgetCommand)Activator.CreateInstance(commandType)!;
            command.IdempotencyKey = "key-1";
            command.Name = "made";
            return command;
        }

        var first = await SendAsync(provider, app, Command());
        var replay = await SendAsync(provider, app, Command());

        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");

        // A legacy event is replayed as a ResourceEvent of its resource type, which it is written as on the wire.
        replay.Result.Should().BeAssignableTo(first.Result is ResourceEvent ? typeof(ResourceEvent) : first.Result.GetType());
        EventIdOf(replay.Result).Should().Be(EventIdOf(first.Result));
        ResourceDataOf(replay.Result).Id.Should().Be("widget-1");
    }

    [Theory]
    [InlineData(typeof(CreateIdempotentDeferredWidgetCommand))]
    [InlineData(typeof(CreateIdempotentLegacyWidgetCommand))]
    [InlineData(typeof(CreateIdempotentEventWidgetCommand))]
    public async Task A_replayed_resource_event_is_audited_once_by_the_first_answer_and_never_again(Type commandType)
    {
        // A resource event is what an app audits and what its clients invalidate their caches from. A replay made no
        // change, so it records no second audit; it answers the client with the same event id, change type and href.
        var audited = new List<string>();

        await using var provider = BuildProvider(services => services
            .AddSingleton<BlueprintAppExecutor>(static sp => new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, new IntegrationTestBlueprintApp(), sp))
            .AddSingleton<Blueprint.Auditing.IResourceEventAuditSink>(new RecordingResourceEventAuditSink(audited)));
        var app = new IntegrationTestBlueprintApp();

        IIdempotentWidgetCommand Command()
        {
            var command = (IIdempotentWidgetCommand)Activator.CreateInstance(commandType)!;
            command.IdempotencyKey = "key-1";
            command.Name = "made";
            return command;
        }

        var first = await SendAsync(provider, app, Command());
        var replay = await SendAsync(provider, app, Command());

        replay.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        EventIdOf(replay.Result).Should().Be(EventIdOf(first.Result));
        audited.Should().Equal("idempotentWidget.created");
    }

    [Fact]
    public async Task A_key_only_resource_event_is_replayed_with_its_change_type_and_ids()
    {
        await using var provider = BuildEventProvider();
        var app = new IntegrationTestBlueprintApp();

        await SendAsync(provider, app, new DeleteIdempotentWidgetCommand { IdempotencyKey = "key-1", Id = "widget-9" });
        var replay = await SendAsync(provider, app, new DeleteIdempotentWidgetCommand { IdempotencyKey = "key-1", Id = "widget-9" });

        var deleted = replay.Result.Should().BeOfType<KeyOnlyResourceEventResult>().Subject;
        deleted.ChangeType.Should().Be(ChangeType.Deleted);
        deleted.EventId.Should().Be("idempotentWidget.deleted");
        deleted.ResourceId.Should().Be("widget-9");
        provider.GetRequiredService<IdempotencyProbe>().Handled.Should().Be(1);
    }

    [Theory]
    [InlineData(typeof(CreateIdempotentDeferredWidgetCommand))]
    [InlineData(typeof(CreateIdempotentLegacyWidgetCommand))]
    public async Task A_clash_at_the_self_querys_save_is_rerun_once_and_replays_the_winners_event_without_committing_the_losers_change(Type commandType)
    {
        await using var provider = BuildEventProvider();
        var app = new IntegrationTestBlueprintApp();
        var probe = provider.GetRequiredService<IdempotencyProbe>();

        IIdempotentWidgetCommand Command()
        {
            var command = (IIdempotentWidgetCommand)Activator.CreateInstance(commandType)!;
            command.IdempotencyKey = "key-1";
            command.Name = "made";
            return command;
        }

        int? winnerSaves = null;

        // The winner commits the key between the loser's lookup and the loser's self query's save, so that save clashes.
        probe.OnHandle = () =>
        {
            probe.OnHandle = null;
            SendAsync(provider, app, Command()).GetAwaiter().GetResult();
            winnerSaves = probe.Saves;
        };

        var loser = await SendAsync(provider, app, Command());

        loser.Context.HttpContext!.Response.Headers["Idempotent-Replayed"].ToString().Should().Be("true");
        ResourceDataOf(loser.Result).Id.Should().Be("widget-1", "the rerun answers with the winner's event, not the loser's own (widget-2)");
        probe.Handled.Should().Be(2, "the winner and the loser's first attempt ran the handler; the rerun did not");
        winnerSaves.Should().BePositive();
        probe.Saves.Should().Be(winnerSaves, "the loser's change was refused with its record, at the self query's save, and its replay saves nothing");
        provider.GetRequiredService<InMemoryIdempotencyRecords>().Committed.Should().ContainSingle();
    }

    private static void AssertHoldsNoSecureData(IdempotencyRecord record)
    {
        // The whole record, as a store writes it: the secret is in no member, and nothing is named for secure data.
        var json = JsonSerializer.Serialize(record);
        json.Should().NotContain(Secret);
        json.Should().NotContainEquivalentOf("secureData");
    }

    private static string EventIdOf(OperationResult result)
    {
        return result switch
        {
            ResourceEventResult r => r.EventId,
            IDeferredResourceEventResult d => d.EventId,
            ResourceEvent e => e.EventId,
            _ => throw new InvalidOperationException(result.GetType().Name),
        };
    }

    private static IdempotentWidgetApiResource ResourceDataOf(OperationResult result)
    {
        return (IdempotentWidgetApiResource)(result switch
        {
            ResourceEventResult r => r.Content,
            IDeferredResourceEventResult d => d.ResolvedContent!,
            ResourceEvent e => e.Data!,
            _ => throw new InvalidOperationException(result.GetType().Name),
        });
    }

    private sealed class RecordingResourceEventAuditSink(List<string> audited) : Blueprint.Auditing.IResourceEventAuditSink
    {
        public Task RecordAsync(string eventId, string resourceId, OperationResult handlerResult, ApiOperationContext context, CancellationToken cancellationToken)
        {
            audited.Add(eventId);
            return Task.CompletedTask;
        }
    }

    private static ServiceProvider BuildEventProvider()
    {
        // A self query is run through the app's executor, as the generated pipeline resolves it.
        return BuildProvider(static services => services.AddSingleton<BlueprintAppExecutor>(static sp =>
            new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, new IntegrationTestBlueprintApp(), sp)));
    }
}

/// <summary>A widget command whose key and name a test sets, whichever result it answers with.</summary>
public interface IIdempotentWidgetCommand : IOperation
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    string? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    string Name { get; set; }
}

/// <summary>Gets a widget as a self query loads it, reporting the load to the probe.</summary>
[AllowAnonymous]
[RootLink("/idempotency/queried-widgets/{Id}")]
public partial class GetIdempotentQueriedWidgetQuery : IQuery<IdempotentWidgetApiResource>
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Handles the query.</summary>
    /// <param name="query">The query.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget, named as the probe says it is now.</returns>
    public static Task<IdempotentWidgetApiResource> HandleAsync(GetIdempotentQueriedWidgetQuery query, IdempotencyProbe probe)
    {
        probe.OnQuery?.Invoke();

        return Task.FromResult(new IdempotentWidgetApiResource { Id = query.Id, Name = probe.QueriedName });
    }
}

/// <summary>Makes a widget, answering with a resource event that carries it, its metadata and secure data.</summary>
[RootLink("/idempotency/event-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateIdempotentEventWidgetCommand : ICommand<ResourceEventResult<IdempotentWidgetApiResource>>, IIdempotentWidgetCommand
{
    /// <inheritdoc />
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <inheritdoc />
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

/// <summary>Makes a widget, answering with a deferred resource event its self query loads.</summary>
[RootLink("/idempotency/deferred-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateIdempotentDeferredWidgetCommand : ICommand<DeferredResourceEventResult<IdempotentWidgetApiResource>>, IIdempotentWidgetCommand
{
    /// <inheritdoc />
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <inheritdoc />
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<DeferredResourceEventResult<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentDeferredWidgetCommand command, IdempotencyProbe probe)
    {
        var id = "widget-" + probe.Handle();

        return Task.FromResult(new DeferredResourceEventResult<IdempotentWidgetApiResource>(ChangeType.Created, "idempotentWidget.created", new GetIdempotentQueriedWidgetQuery { Id = id })
            .WithMetadata("source", "handler")
            .WithSecureData("token", "s3cr3t-never-stored"));
    }
}

/// <summary>Makes a widget, answering with a legacy resource event its self query loads, as Signature365's commands do.</summary>
[RootLink("/idempotency/legacy-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreateIdempotentLegacyWidgetCommand : ICommand<ResourceEvent<IdempotentWidgetApiResource>>, IIdempotentWidgetCommand
{
    /// <inheritdoc />
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <inheritdoc />
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<ResourceEvent<IdempotentWidgetApiResource>> HandleAsync(CreateIdempotentLegacyWidgetCommand command, IdempotencyProbe probe)
    {
        var id = "widget-" + probe.Handle();

        return Task.FromResult(new ResourceCreated<IdempotentWidgetApiResource>(new GetIdempotentQueriedWidgetQuery { Id = id })
            .WithMetadata("source", "handler")
            .WithSecureData("token", "s3cr3t-never-stored"));
    }
}

/// <summary>Deletes a widget, answering with its key only.</summary>
[RootLink("/idempotency/widgets/{Id}/delete")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class DeleteIdempotentWidgetCommand : ICommand<KeyOnlyResourceEventResult>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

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
