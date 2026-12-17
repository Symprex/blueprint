using AwesomeAssertions;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Marten;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #242, against a real PostgreSQL and the Marten store: a command with no <c>[IdempotencyKey]</c> property, covered
/// by its app's <c>UseIdempotencyKeys()</c>, answers a repeat from the record committed with the first answer's change, and a
/// concurrent duplicate's refused save is rerun, with no <c>[RetryOn]</c> of its own, to replay the winner (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide
/// keys).
/// </summary>
public partial class IdempotencyKeyPostgresIntegrationTests
{
    [PostgresFact]
    public async Task An_app_wide_key_repeat_is_answered_from_the_record_committed_with_the_first_change()
    {
        await using var database = await IdempotencyDatabase.CreateAsync(useAppWideKeys: true);

        var first = await database.SendAsync(AppWideWidget(), key: "key-1");
        var repeat = await database.SendAsync(AppWideWidget(), key: "key-1");

        WidgetId(first).Should().Be("widget-1");
        first.Replayed.Should().BeFalse();
        WidgetId(repeat).Should().Be("widget-1");
        repeat.Replayed.Should().BeTrue();
        database.Probe.Handled.Should().Be(1, "the repeat is answered from the record, not by the handler");
        (await database.WidgetIdsAsync()).Should().Equal("widget-1");
        (await database.RecordsAsync()).Should().ContainSingle().Which.Id.Should().Be("Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines.CreatePostgresAppWideWidgetCommand/user-1/key-1");
    }

    [PostgresFact]
    public async Task Two_concurrent_requests_with_one_app_wide_key_commit_one_change_and_the_loser_is_rerun_to_replay_the_winner()
    {
        await using var database = await IdempotencyDatabase.CreateAsync(useAppWideKeys: true);
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();

        var results = await Task.WhenAll(
            Task.Run(() => database.SendAsync(AppWideWidget(), tenant: "tenant-a", key: "key-1")),
            Task.Run(() => database.SendAsync(AppWideWidget(), tenant: "tenant-a", key: "key-1")));

        var winner = WidgetId(results[0]);
        WidgetId(results[1]).Should().Be(winner, "the loser answers with the winner's result, not its own");
        results.Count(static r => r.Replayed).Should().Be(1, "only the request whose save clashed is a replay");
        database.Probe.Handled.Should().Be(2, "both requests ran the handler once; the loser's rerun replayed");
        (await database.WidgetIdsAsync()).Should().Equal([winner], "the loser's change was not committed without its record");
        (await database.RecordsAsync("tenant-a")).Should().ContainSingle().Which.Content.Should().Contain(winner);
    }

    private static CreatePostgresAppWideWidgetCommand AppWideWidget()
    {
        return new CreatePostgresAppWideWidgetCommand { Name = "first" };
    }
}

/// <summary>Makes a widget, saving it in the scope's Marten session, with no key property and no retry policy of its own.</summary>
[RootLink("/app-wide-idempotency/postgres-widgets")]
[HttpPost]
public partial class CreatePostgresAppWideWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="session">The scope's session.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreatePostgresAppWideWidgetCommand command, IDocumentSession session, IdempotencyProbe probe)
    {
        var widget = new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name };

        session.Insert(new IdempotentWidgetDocument { Id = widget.Id, Name = widget.Name });

        return Task.FromResult(OkResult.For(widget));
    }
}
