using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Marten;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #213, against a real PostgreSQL: a command answering with a resource event has its record, the event and its data
/// as the handler gave them, committed with the change by the pipeline's save; a repeat is answered with that stored event,
/// never with the resource loaded again; and a concurrent duplicate's save is refused with its change, rerun by the key's
/// own <c>db-concurrency-conflict</c> rerun, and replays the winner's event.
/// </summary>
public partial class IdempotencyKeyPostgresIntegrationTests
{
    private const string PostgresSecret = "s3cr3t-never-stored";

    [PostgresFact]
    public async Task A_resource_events_record_commits_with_the_change_and_a_repeat_replays_the_stored_event_even_after_the_resource_changed()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();

        var first = await database.SendAsync(EventWidget("key-1"));
        await database.RenameWidgetAsync("widget-1", "renamed since");
        var repeat = await database.SendAsync(EventWidget("key-1"));

        first.Replayed.Should().BeFalse();
        repeat.Replayed.Should().BeTrue();

        var replayed = repeat.Result.Should().BeOfType<ResourceEventResult<IdempotentWidgetApiResource>>().Subject;
        replayed.EventId.Should().Be(((ResourceEventResult)first.Result).EventId);
        replayed.ChangeType.Should().Be(ChangeType.Created);
        replayed.ResourceId.Should().Be("widget-1");
        ((IdempotentWidgetApiResource)replayed.Content).Name.Should().Be("first", "a replay answers with what the first request returned, not the resource as it is now");
        database.Probe.Handled.Should().Be(1);
        (await database.WidgetIdsAsync()).Should().Equal("widget-1");

        var record = (await database.RecordsAsync()).Should().ContainSingle().Subject;
        record.ResourceEvent!.Kind.Should().Be(IdempotencyResourceEventKind.ResourceEventResult);
        JsonSerializer.Serialize(record).Should().NotContain(PostgresSecret);
    }

    [PostgresFact]
    public async Task Two_concurrent_resource_events_with_one_key_commit_one_change_and_the_loser_replays_the_winners_event()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();

        var results = await Task.WhenAll(
            Task.Run(() => database.SendAsync(EventWidget("key-1"), tenant: "tenant-a")),
            Task.Run(() => database.SendAsync(EventWidget("key-1"), tenant: "tenant-a")));

        var winner = EventWidgetId(results[0]);
        EventWidgetId(results[1]).Should().Be(winner, "the loser answers with the winner's event, not its own");
        results.Count(static r => r.Replayed).Should().Be(1, "only the request whose save clashed is a replay");
        database.Probe.Handled.Should().Be(2, "both requests ran the handler once; the loser's rerun replayed");
        (await database.WidgetIdsAsync()).Should().Equal([winner], "the loser's change was refused with its record");
        (await database.RecordsAsync("tenant-a")).Should().ContainSingle().Which.ResourceEvent!.ResourceId.Should().Be(winner);
    }

    private static CreatePostgresIdempotentEventWidgetCommand EventWidget(string key)
    {
        return new CreatePostgresIdempotentEventWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key), Name = "first" };
    }

    private static string EventWidgetId((OperationResult Result, bool Replayed) sent)
    {
        return ((IdempotentWidgetApiResource)sent.Result.Should().BeAssignableTo<ResourceEventResult>().Subject.Content).Id;
    }
}

/// <summary>Makes a widget, saving it in the scope's Marten session, and answers with a resource event that carries it.</summary>
[RootLink("/idempotency/postgres-event-widgets")]
[HttpPost]
public partial class CreatePostgresIdempotentEventWidgetCommand : ICommand<ResourceEventResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="session">The scope's session.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<ResourceEventResult<IdempotentWidgetApiResource>> HandleAsync(CreatePostgresIdempotentEventWidgetCommand command, IDocumentSession session, IdempotencyProbe probe)
    {
        var id = "widget-" + probe.Handle();

        session.Insert(new IdempotentWidgetDocument { Id = id, Name = command.Name });

        return Task.FromResult(new ResourceEventResult<IdempotentWidgetApiResource>(ChangeType.Created, "idempotentWidget.created", id, new IdempotentWidgetApiResource { Id = id, Name = command.Name })
            .WithSecureData("token", "s3cr3t-never-stored"));
    }
}
