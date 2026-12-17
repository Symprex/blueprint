using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Idempotency;
using Blueprint.Marten;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tenancy;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Npgsql;
using NSubstitute;
using Weasel.Core;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #203, against a real PostgreSQL through the generated pipeline and the Marten idempotency store, registered as an
/// app registers it (<c>AddMarten()</c>, <c>AddBlueprintMartenWithTenancy()</c> and <c>AddMartenIdempotencyStore()</c>): a repeat is answered from the record committed
/// with the first answer's change, a changed request with a used key gets a 422, a concurrent duplicate's refused save is
/// rerun by <c>[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]</c> and replays the winner, each tenant's keys are its own,
/// and an expired record is replaced by the request that runs again (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// These need a database, so they are <see cref="PostgresFactAttribute"/>s, run against the container the test process
/// starts or the database <c>BLUEPRINT_TEST_POSTGRES</c> names.
/// <see cref="IdempotencyKeyIntegrationTests"/> proves the pipeline's side with no database.
/// </remarks>
public partial class IdempotencyKeyPostgresIntegrationTests
{
    [PostgresFact]
    public async Task A_repeat_is_answered_from_the_record_committed_with_the_first_change_and_the_handler_runs_once()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();

        var first = await database.SendAsync(Widget("key-1"));
        var repeat = await database.SendAsync(Widget("key-1"));

        WidgetId(first).Should().Be("widget-1");
        first.Replayed.Should().BeFalse();

        var replayed = repeat.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Subject;
        replayed.Content.Id.Should().Be("widget-1");
        replayed.Content.Name.Should().Be("first");
        replayed.Headers["X-Widget-Version"].ToString().Should().Be("3", "the headers the result set are restored from the record");
        repeat.Replayed.Should().BeTrue();

        database.Probe.Handled.Should().Be(1, "the repeat is answered from the record, not by the handler");
        (await database.WidgetIdsAsync()).Should().Equal("widget-1");
    }

    [PostgresFact]
    public async Task A_changed_request_sent_with_a_used_key_is_refused_with_a_422_and_changes_nothing()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();

        await database.SendAsync(Widget("key-1"));
        var changed = await database.SendAsync(Widget("key-1", name: "second"));

        changed.Result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.HttpStatus.Should().Be(422);
        database.Probe.Attempts.Should().Be(1);
        (await database.WidgetIdsAsync()).Should().Equal("widget-1");
        (await database.RecordsAsync()).Should().ContainSingle().Which.Content.Should().Contain("\"Name\":\"first\"");
    }

    [PostgresFact]
    public async Task Two_concurrent_requests_with_one_key_commit_one_change_and_the_loser_is_rerun_to_replay_the_winner()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();

        var results = await Task.WhenAll(
            Task.Run(() => database.SendAsync(Widget("key-1"), tenant: "tenant-a")),
            Task.Run(() => database.SendAsync(Widget("key-1"), tenant: "tenant-a")));

        var winner = WidgetId(results[0]);
        WidgetId(results[1]).Should().Be(winner, "the loser answers with the winner's result, not its own");
        results.Count(static r => r.Replayed).Should().Be(1, "only the request whose save clashed is a replay");
        database.Probe.Handled.Should().Be(2, "both requests ran the handler once; the loser's rerun replayed");
        (await database.WidgetIdsAsync()).Should().Equal([winner], "the loser's change was not committed without its record");
        (await database.RecordsAsync("tenant-a")).Should().ContainSingle().Which.Content.Should().Contain(winner);
    }

    [PostgresFact]
    public async Task The_same_key_in_another_tenant_is_run_again_and_each_tenant_is_answered_with_its_own_result()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();

        var first = await database.SendAsync(Widget("key-1"), tenant: "tenant-a");
        var other = await database.SendAsync(Widget("key-1"), tenant: "tenant-b");
        var firstRepeat = await database.SendAsync(Widget("key-1"), tenant: "tenant-a");
        var otherRepeat = await database.SendAsync(Widget("key-1"), tenant: "tenant-b");

        WidgetId(first).Should().Be("widget-1");
        WidgetId(other).Should().Be("widget-2", "another tenant's record of the key is never answered with");
        other.Replayed.Should().BeFalse();
        WidgetId(firstRepeat).Should().Be("widget-1");
        WidgetId(otherRepeat).Should().Be("widget-2");
        firstRepeat.Replayed.Should().BeTrue();
        otherRepeat.Replayed.Should().BeTrue();
        database.Probe.Handled.Should().Be(2);
        (await database.RecordsAsync("tenant-a")).Should().ContainSingle().Which.Content.Should().Contain("widget-1");
        (await database.RecordsAsync("tenant-b")).Should().ContainSingle().Which.Content.Should().Contain("widget-2");
    }

    [PostgresFact]
    public async Task An_expired_record_is_replaced_by_the_request_that_runs_again_and_a_repeat_of_it_replays_the_new_result()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();

        await database.SendAsync(Widget("key-1"));
        database.Time.Advance(TimeSpan.FromHours(24));
        var again = await database.SendAsync(Widget("key-1"));
        var repeat = await database.SendAsync(Widget("key-1"));

        WidgetId(again).Should().Be("widget-2");
        again.Replayed.Should().BeFalse("the expired record is treated as absent");
        WidgetId(repeat).Should().Be("widget-2");
        repeat.Replayed.Should().BeTrue();
        database.Probe.Handled.Should().Be(2);
        (await database.WidgetIdsAsync()).Should().Equal("widget-1", "widget-2");

        var record = (await database.RecordsAsync()).Should().ContainSingle().Subject;
        record.Content.Should().Contain("widget-2");
        record.ExpiresAt.Should().Be(IdempotencyDatabase.Start.AddHours(48), "a day from the request that replaced it");
    }

    [PostgresFact]
    public async Task Two_concurrent_requests_replacing_an_expired_record_commit_one_change_and_the_loser_replays_the_winner()
    {
        await using var database = await IdempotencyDatabase.CreateAsync();

        await database.SendAsync(Widget("key-1"), tenant: "tenant-a");
        database.Time.Advance(TimeSpan.FromHours(24));
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();

        var results = await Task.WhenAll(
            Task.Run(() => database.SendAsync(Widget("key-1"), tenant: "tenant-a")),
            Task.Run(() => database.SendAsync(Widget("key-1"), tenant: "tenant-a")));

        var winner = WidgetId(results[0]);
        winner.Should().NotBe("widget-1", "the expired record is not replayed");
        WidgetId(results[1]).Should().Be(winner);
        results.Count(static r => r.Replayed).Should().Be(1);
        database.Probe.Handled.Should().Be(3, "the first request and both of the concurrent ones ran the handler");
        (await database.WidgetIdsAsync()).Should().Equal(["widget-1", winner], "the loser's change was not committed");
        (await database.RecordsAsync("tenant-a")).Should().ContainSingle().Which.Content.Should().Contain(winner);
    }

    private static CreatePostgresIdempotentWidgetCommand Widget(string key, string name = "first")
    {
        return new CreatePostgresIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key), Name = name };
    }

    private static string WidgetId((OperationResult Result, bool Replayed) sent)
    {
        return sent.Result.Should().BeOfType<OkResult<IdempotentWidgetApiResource>>().Subject.Content.Id;
    }

    /// <summary>
    /// A Marten store on a schema of its own, dropped when disposed, registered as an app registers it, and the pipeline
    /// services around it.
    /// </summary>
    private sealed class IdempotencyDatabase : IAsyncDisposable
    {
        /// <summary>When the tests' clock starts: later than the database's, so expiry judged by any other clock is caught.</summary>
        public static readonly DateTimeOffset Start = new(2030, 6, 1, 9, 30, 0, TimeSpan.Zero);

        private readonly string _connectionString;
        private readonly string _schema;
        private readonly ServiceProvider _provider;
        private Barrier? _barrier;

        private IdempotencyDatabase(string connectionString, string schema, ServiceProvider provider)
        {
            this._connectionString = connectionString;
            this._schema = schema;
            this._provider = provider;
        }

        public IdempotencyProbe Probe => this._provider.GetRequiredService<IdempotencyProbe>();

        public AdjustableTimeProvider Time => (AdjustableTimeProvider)this._provider.GetRequiredService<TimeProvider>();

        public static async Task<IdempotencyDatabase> CreateAsync(bool useAppWideKeys = false)
        {
            var connectionString = await PostgresFactAttribute.GetConnectionStringAsync();

            // Connect once up front, so a database that is not running fails here with the start command rather than
            // with a socket error from deep inside Marten.
            await (await PostgresFactAttribute.OpenConnectionAsync()).DisposeAsync();
            var schema = "bp_test_" + Guid.NewGuid().ToString("N")[..12];

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(useAppWideKeys ? AppWithAppWideKeys() : new IntegrationTestBlueprintApp());
            services.AddSingleton<BlueprintAppExecutor>(static sp =>
                new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, sp.GetRequiredService<IntegrationTestBlueprintApp>(), sp));
            services.AddSingleton<IdempotencyProbe>();
            services.AddSingleton<TimeProvider>(new AdjustableTimeProvider(Start));
            services.AddSingleton<ITenantAccessor, AsyncLocalTenantAccessor>();
            services.AddScoped<Blueprint.Http.IResourceLinkGenerator, Blueprint.Http.EntityOperationResourceLinkGenerator>();
            services.AddScoped<IApiAuthoriserAggregator, ApiAuthoriserAggregator>();
            services.AddMarten(options =>
            {
                options.Connection(connectionString);
                options.DatabaseSchemaName = schema;
                options.AutoCreateSchemaObjects = AutoCreate.All;
                options.Schema.For<IdempotentWidgetDocument>();
            });
            services.AddBlueprintMartenWithTenancy();
            services.AddMartenIdempotencyStore();

            var provider = services.BuildServiceProvider();

            // Created before any request, so concurrent requests do not race to create them.
            await provider.GetRequiredService<IDocumentStore>().Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            return new IdempotencyDatabase(connectionString, schema, provider);
        }

        /// <summary>Builds the test app as <c>AddBlueprintApi(b => b.UseIdempotencyKeys())</c> builds it, its eligible commands covered.</summary>
        private static IntegrationTestBlueprintApp AppWithAppWideKeys()
        {
            using var services = new ServiceCollection().AddLogging().AddIntegrationTestBlueprintApi(static builder => builder.UseIdempotencyKeys()).BuildServiceProvider();

            return services.GetRequiredService<IntegrationTestBlueprintApp>();
        }

        /// <summary>
        /// Holds the next two handler runs until both have started, so both requests have looked their key up, and found no
        /// live record, before either saves.
        /// </summary>
        public void HoldTheNextTwoHandlersUntilBothHaveStarted()
        {
            var barrier = this._barrier = new Barrier(2);
            var arrived = 0;

            this.Probe.OnHandle = () =>
            {
                if (Interlocked.Increment(ref arrived) <= 2 && !barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The other request never reached its handler.");
                }
            };
        }

        /// <summary>
        /// Runs <paramref name="operation"/>'s generated pipeline in a scope of its own, as <c>user-1</c> of
        /// <paramref name="tenant"/>, or of no tenant, sending <paramref name="key"/>, if any, as its <c>Idempotency-Key</c> header.
        /// </summary>
        /// <returns>The result, and whether it was answered from a record.</returns>
        public async Task<(OperationResult Result, bool Replayed)> SendAsync(IOperation operation, string? tenant = null, string? key = null)
        {
            // Flows into the pipeline and its rerun, whose sessions are opened for it.
            this._provider.GetRequiredService<ITenantAccessor>().Current = tenant;

            var app = this._provider.GetRequiredService<IntegrationTestBlueprintApp>();
            var executor = this._provider.GetRequiredService<BlueprintAppExecutor>();
            await using var scope = this._provider.CreateAsyncScope();
            var httpContext = new DefaultHttpContext();

            if (key is not null)
            {
                httpContext.Request.Headers["Idempotency-Key"] = key;
            }

            var user = Substitute.For<IUserAuthorisationContext>();
            user.Id.Returns("user-1");

            var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(operation.GetType()), CancellationToken.None)
            {
                Operation = operation,
                HttpContext = httpContext,
                BaseUri = "https://api.example.test/",
                SkipAuthorisation = true,
                UserAuthorisationContext = user,
            };

            var result = await executor.GetPipeline(operation.GetType()).ExecuteAsync(context);

            return (result, httpContext.Response.Headers.ContainsKey("Idempotent-Replayed"));
        }

        /// <summary>Renames a committed widget, as a later request would.</summary>
        public async Task RenameWidgetAsync(string id, string name)
        {
            await using var session = this._provider.GetRequiredService<IDocumentStore>().LightweightSession();

            var widget = await session.LoadAsync<IdempotentWidgetDocument>(id) ?? throw new InvalidOperationException($"No widget {id}.");
            widget.Name = name;
            session.Update(widget);
            await session.SaveChangesAsync();
        }

        /// <summary>Gets the ids of the committed widgets, in order.</summary>
        public async Task<IReadOnlyList<string>> WidgetIdsAsync()
        {
            await using var session = this._provider.GetRequiredService<IDocumentStore>().QuerySession();

            var widgets = await session.Query<IdempotentWidgetDocument>().ToListAsync();

            return widgets.Select(static w => w.Id).Order(StringComparer.Ordinal).ToList();
        }

        /// <summary>Gets the committed idempotency records of <paramref name="tenant"/>, or of no tenant.</summary>
        public async Task<IReadOnlyList<IdempotencyRecord>> RecordsAsync(string? tenant = null)
        {
            var store = this._provider.GetRequiredService<IDocumentStore>();
            await using var session = tenant is null ? store.QuerySession() : store.QuerySession(tenant);

            return await session.Query<IdempotencyRecord>().ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            this._barrier?.Dispose();
            await this._provider.DisposeAsync();

            await using var connection = new NpgsqlConnection(this._connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"drop schema if exists {this._schema} cascade", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>A clock the test moves on.</summary>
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
}

/// <summary>A widget <see cref="CreatePostgresIdempotentWidgetCommand"/> saves.</summary>
public sealed class IdempotentWidgetDocument
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>Makes a widget, saving it in the scope's Marten session, and answers with it and a header.</summary>
[RootLink("/idempotency/postgres-widgets")]
[HttpPost]
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class CreatePostgresIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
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
    /// <returns>The widget.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(CreatePostgresIdempotentWidgetCommand command, IDocumentSession session, IdempotencyProbe probe)
    {
        var widget = new IdempotentWidgetApiResource { Id = "widget-" + probe.Handle(), Name = command.Name };

        session.Insert(new IdempotentWidgetDocument { Id = widget.Id, Name = widget.Name });

        return Task.FromResult(OkResult.For(widget, new Dictionary<string, StringValues> { ["X-Widget-Version"] = "3" }));
    }
}
