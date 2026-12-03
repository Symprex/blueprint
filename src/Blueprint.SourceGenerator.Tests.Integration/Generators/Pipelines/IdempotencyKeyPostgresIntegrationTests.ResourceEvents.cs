using System.Text.Json;
using Blueprint.Http;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Persistence;
using Blueprint.Retry;
using FluentAssertions;
using Marten;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #213, against a real PostgreSQL: a command answering with a self-queried resource event has its record inserted in
/// the Marten session before its self query's save, so the record commits with the change in that save, and a concurrent
/// duplicate's save is refused with its change, rerun by <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c>, and
/// replays the winner's event, its data loaded again by the self query.
/// </summary>
public partial class IdempotencyKeyPostgresIntegrationTests
{
    [PostgresFact]
    public async Task A_self_queried_events_record_commits_in_the_save_before_its_self_query_and_a_repeat_replays_the_event()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();
        int? recordsAtSelfQuery = null;

        // The self query runs after the save it needs, so what is committed when it runs is what that save wrote.
        database.Probe.OnQuery = () => recordsAtSelfQuery = database.RecordsAsync().GetAwaiter().GetResult().Count;

        var first = await database.SendAsync(EventWidget("key-1"));
        database.Probe.OnQuery = null;
        var repeat = await database.SendAsync(EventWidget("key-1"));

        recordsAtSelfQuery.Should().Be(1, "the record was committed by the self query's save, with the widget");
        EventWidgetId(first).Should().Be("widget-1");
        first.Replayed.Should().BeFalse();

        var replayed = repeat.Result.Should().BeAssignableTo<ResourceEvent>().Subject;
        repeat.Replayed.Should().BeTrue();
        replayed.EventId.Should().Be(((ResourceEvent)first.Result).EventId);
        replayed.ChangeType.Should().Be(ResourceEventChangeType.Created);
        EventWidgetId(repeat).Should().Be("widget-1", "the self query loads the committed widget again");
        replayed.Href.Should().Be("https://api.example.test/idempotency/widgets/widget-1");
        database.Probe.Handled.Should().Be(1);
        (await database.WidgetIdsAsync()).Should().Equal("widget-1");

        var record = (await database.RecordsAsync()).Should().ContainSingle().Subject;
        record.ResourceEvent!.Kind.Should().Be(IdempotencyResourceEventKind.ResourceEvent);
        record.ResourceEvent.SelfQueryOperation.Should().Be(typeof(GetPostgresIdempotentWidgetQuery).FullName);
        JsonSerializer.Serialize(record).Should().NotContain(PostgresSecret);
    }

    [PostgresFact]
    public async Task Two_concurrent_self_queried_events_with_one_key_commit_one_change_and_the_loser_replays_the_winners_event()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();

        var results = await Task.WhenAll(
            Task.Run(() => database.SendAsync(EventWidget("key-1"), tenant: "tenant-a")),
            Task.Run(() => database.SendAsync(EventWidget("key-1"), tenant: "tenant-a")));

        var winner = EventWidgetId(results[0]);
        EventWidgetId(results[1]).Should().Be(winner, "the loser answers with the winner's event, not its own");
        results.Count(static r => r.Replayed).Should().Be(1, "only the request whose self query's save clashed is a replay");
        database.Probe.Handled.Should().Be(2, "both requests ran the handler once; the loser's rerun replayed");
        (await database.WidgetIdsAsync()).Should().Equal([winner], "the loser's change was refused with its record, in the self query's save");
        (await database.RecordsAsync("tenant-a")).Should().ContainSingle().Which.ResourceEvent!.SelfQuery.Should().Contain(winner);
    }

    private const string PostgresSecret = "s3cr3t-never-stored";

    private static CreatePostgresIdempotentEventWidgetCommand EventWidget(string key)
    {
        return new CreatePostgresIdempotentEventWidgetCommand { IdempotencyKey = key, Name = "first" };
    }

    private static string EventWidgetId((OperationResult Result, bool Replayed) sent)
    {
        return ((IdempotentWidgetApiResource)sent.Result.Should().BeAssignableTo<ResourceEvent>().Subject.Data!).Id;
    }
}

/// <summary>Loads a widget <see cref="CreatePostgresIdempotentEventWidgetCommand"/> saved: its event's self query.</summary>
[AllowAnonymous]
[RootLink("/idempotency/postgres-widgets/{Id}")]
public partial class GetPostgresIdempotentWidgetQuery : IQuery<IdempotentWidgetApiResource>
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Handles the query.</summary>
    /// <param name="query">The query.</param>
    /// <param name="session">The scope's session.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static async Task<IdempotentWidgetApiResource> HandleAsync(GetPostgresIdempotentWidgetQuery query, IDocumentSession session, IdempotencyProbe probe)
    {
        probe.OnQuery?.Invoke();

        var widget = await session.LoadAsync<IdempotentWidgetDocument>(query.Id) ?? throw new InvalidOperationException($"No widget {query.Id}.");

        return new IdempotentWidgetApiResource { Id = widget.Id, Name = widget.Name };
    }
}

/// <summary>Makes a widget, saving it in the scope's Marten session, and answers with a legacy event its self query loads.</summary>
[RootLink("/idempotency/postgres-event-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreatePostgresIdempotentEventWidgetCommand : ICommand<ResourceEvent<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey]
    [FromHeader("Idempotency-Key")]
    public string? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="session">The scope's session.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The event.</returns>
    public static Task<ResourceEvent<IdempotentWidgetApiResource>> HandleAsync(CreatePostgresIdempotentEventWidgetCommand command, IDocumentSession session, IdempotencyProbe probe)
    {
        var id = "widget-" + probe.Handle();

        session.Insert(new IdempotentWidgetDocument { Id = id, Name = command.Name });

        return Task.FromResult(new ResourceCreated<IdempotentWidgetApiResource>(new GetPostgresIdempotentWidgetQuery { Id = id })
            .WithSecureData("token", "s3cr3t-never-stored"));
    }
}
