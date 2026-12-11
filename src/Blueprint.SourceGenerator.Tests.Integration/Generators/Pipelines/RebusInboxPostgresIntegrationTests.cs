using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Idempotency;
using Blueprint.Marten;
using Blueprint.Marten.MessageInbox;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Messaging;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Rebus;
using Blueprint.Retry;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tenancy;
using Marten;
using Marten.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rebus.Bus;
using Rebus.Messages;
using Rebus.Retry.Simple;
using Rebus.Transport.InMem;
using Weasel.Core;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #206, against a real PostgreSQL through the generated pipeline, the Marten message inbox and a real bus on
/// the in-memory transport, registered as an app registers them (<c>AddMarten()</c>, <c>AddBlueprintMartenWithTenancy()</c>,
/// <c>AddMartenMessageInbox()</c>, <c>AddBlueprintRebus()</c>): the message id is inserted into the handler's own session
/// and committed with its change, a redelivery is dropped, two deliveries at once commit one change, and the store's
/// inbox's clean-up deletes an expired id (ADR 0004). The idempotency store is registered too, for the keyed operation.
/// </summary>
/// <remarks>
/// These need a database, so they are <see cref="PostgresFactAttribute"/>s. <see cref="RebusInboxIntegrationTests"/> proves
/// the pipeline's side with no database.
/// </remarks>
public class RebusInboxPostgresIntegrationTests
{
    private const string InputQueue = "rebus-inbox-postgres-tests";

    [PostgresFact]
    public async Task A_redelivered_message_is_dropped_and_its_change_committed_once_with_its_id()
    {
        await using var database = await InboxDatabase.CreateAsync();
        var messageId = Guid.NewGuid().ToString();

        await database.SendAsync(new PostgresInboxRebusCommand { Name = "first" }, messageId);
        (await database.WaitForAsync(() => database.Probe.Committed >= 1)).Should().BeTrue("the first delivery must have committed");
        await database.SendAsync(new PostgresInboxRebusCommand { Name = "second" }, messageId);
        await database.SendMarkerAndWaitAsync();

        database.ErrorDetails().Should().BeNull();
        database.Probe.Handled.Should().Be(1);
        (await database.WidgetNamesAsync()).Should().Equal("first");

        var record = (await database.RecordsAsync()).Should().ContainSingle().Subject;
        record.Id.Should().Be(MessageInboxEntry.CreateId(InputQueue, messageId));
        record.ExpiresAt.Should().Be(InboxDatabase.Start.AddDays(7));
    }

    [PostgresFact]
    public async Task Two_deliveries_at_once_commit_one_change_and_the_loser_is_rerun_by_RetryOn_and_dropped()
    {
        await using var database = await InboxDatabase.CreateAsync(workers: 2);
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();
        var messageId = Guid.NewGuid().ToString();

        await database.SendAsync(new RetryingPostgresInboxRebusCommand { Name = "a" }, messageId);
        await database.SendAsync(new RetryingPostgresInboxRebusCommand { Name = "b" }, messageId);
        (await database.WaitForAsync(() => database.Probe.Committed >= 1 && database.Probe.Handled >= 2 && database.Probe.Dropped >= 1))
            .Should().BeTrue("both deliveries must end: the winner committed, and the loser was rerun and dropped");

        database.ErrorDetails().Should().BeNull("the loser's refused save is rerun, finds the winner's id and is dropped");
        database.Probe.Handled.Should().Be(2, "both ran their handler before either saved");
        (await database.WidgetNamesAsync()).Should().ContainSingle();
        (await database.RecordsAsync()).Should().ContainSingle();
    }

    [PostgresFact]
    public async Task Two_deliveries_at_once_without_RetryOn_commit_one_change_and_Rebus_retries_the_loser_which_is_dropped()
    {
        await using var database = await InboxDatabase.CreateAsync(workers: 2, maxDeliveryAttempts: 2);
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();
        var messageId = Guid.NewGuid().ToString();

        await database.SendAsync(new PostgresInboxRebusCommand { Name = "a" }, messageId);
        await database.SendAsync(new PostgresInboxRebusCommand { Name = "b" }, messageId);
        (await database.WaitForAsync(() => database.Probe.Committed >= 1 && database.Probe.Handled >= 2 && database.Probe.Dropped >= 1))
            .Should().BeTrue("both deliveries must end: the winner committed, and the loser was rerun and dropped");

        database.ErrorDetails().Should().BeNull("Rebus's retry of the loser finds the winner's id and is dropped");
        database.Probe.Handled.Should().Be(2);
        (await database.WidgetNamesAsync()).Should().ContainSingle();
    }

    [PostgresFact]
    public async Task Two_deliveries_at_once_of_an_operation_with_an_idempotency_key_are_settled_by_the_rerun_the_key_implies()
    {
        // #216: a stored idempotency key brings its own db-concurrency-conflict rerun. With one delivery attempt only, it is
        // that rerun, not Rebus's retry, that runs the loser of the inbox's insert again and drops it.
        await using var database = await InboxDatabase.CreateAsync(workers: 2, maxDeliveryAttempts: 1);
        database.HoldTheNextTwoHandlersUntilBothHaveStarted();
        var messageId = Guid.NewGuid().ToString();

        await database.SendAsync(new KeyedPostgresInboxRebusCommand { Name = "a" }, messageId);
        await database.SendAsync(new KeyedPostgresInboxRebusCommand { Name = "b" }, messageId);
        (await database.WaitForAsync(() => database.Probe.Committed >= 1 && database.Probe.Handled >= 2 && database.Probe.Dropped >= 1))
            .Should().BeTrue("both deliveries must end: the winner committed, and the loser was rerun and dropped");

        database.ErrorDetails().Should().BeNull("the implied rerun of the loser finds the winner's id and is dropped");
        database.Probe.Handled.Should().Be(2);
        (await database.WidgetNamesAsync()).Should().ContainSingle();
        (await database.RecordsAsync()).Should().ContainSingle()
            .Which.Id.Should().Be(MessageInboxEntry.CreateId(InputQueue, messageId));
    }

    [PostgresFact]
    public async Task An_operation_answering_with_a_resource_event_commits_its_id_in_the_self_querys_save_and_a_redelivery_is_dropped()
    {
        // #213 (through #216): the self query saves before it loads, so the inbox record, added once the handler has
        // succeeded, must be committed by that save with the change, and a redelivery must run neither the handler nor the
        // self query again.
        await using var database = await InboxDatabase.CreateAsync();
        var messageId = Guid.NewGuid().ToString();
        int? recordsAtSelfQuery = null;
        database.Probe.OnQuery = async () => recordsAtSelfQuery = (await database.RecordsAsync()).Count;

        await database.SendAsync(new ResourceEventPostgresInboxRebusCommand { Name = "first" }, messageId);
        (await database.WaitForAsync(() => database.Probe.Committed >= 1 && database.Probe.Queries >= 1))
            .Should().BeTrue("the first delivery must have committed and run its self query");
        database.Probe.OnQuery = null;
        await database.SendAsync(new ResourceEventPostgresInboxRebusCommand { Name = "second" }, messageId);
        await database.SendMarkerAndWaitAsync();

        database.ErrorDetails().Should().BeNull();
        recordsAtSelfQuery.Should().Be(1, "the self query's save committed the inbox record with the widget");
        database.Probe.Handled.Should().Be(1);
        database.Probe.Queries.Should().Be(1, "a dropped redelivery runs no self query");
        (await database.WidgetNamesAsync()).Should().Equal("first");

        var record = (await database.RecordsAsync()).Should().ContainSingle().Subject;
        record.Id.Should().Be(MessageInboxEntry.CreateId(InputQueue, messageId));
    }

    [PostgresFact]
    public async Task The_inboxs_clean_up_deletes_an_expired_id_and_a_redelivery_after_it_is_handled_again()
    {
        await using var database = await InboxDatabase.CreateAsync(retention: TimeSpan.FromHours(1));
        var messageId = Guid.NewGuid().ToString();

        await database.SendAsync(new PostgresInboxRebusCommand { Name = "first" }, messageId);
        (await database.WaitForAsync(() => database.Probe.Committed >= 1)).Should().BeTrue("the first delivery must have committed");

        database.Time.Advance(TimeSpan.FromHours(1));
        (await database.CleanUpAsync()).Should().Be(1);
        (await database.RecordsAsync()).Should().BeEmpty();

        await database.SendAsync(new PostgresInboxRebusCommand { Name = "again" }, messageId);
        await database.WaitForAsync(() => database.Probe.Handled >= 2);
        await database.SendMarkerAndWaitAsync();

        database.ErrorDetails().Should().BeNull();
        (await database.WidgetNamesAsync()).Should().BeEquivalentTo("first", "again");
        (await database.RecordsAsync()).Should().ContainSingle().Which.ExpiresAt.Should().Be(InboxDatabase.Start.AddHours(2));
    }

    private sealed class InboxDatabase : IAsyncDisposable
    {
        /// <summary>When the tests' clock starts: later than the database's, so expiry judged by any other clock is caught.</summary>
        public static readonly DateTimeOffset Start = new(2030, 6, 1, 9, 30, 0, TimeSpan.Zero);

        private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(30);

        private readonly string _connectionString;
        private readonly string _schema;
        private readonly ServiceProvider _provider;
        private readonly InMemNetwork _network;
        private Barrier? _barrier;

        private InboxDatabase(string connectionString, string schema, ServiceProvider provider, InMemNetwork network)
        {
            this._connectionString = connectionString;
            this._schema = schema;
            this._provider = provider;
            this._network = network;
        }

        public RebusInboxPostgresProbe Probe => this._provider.GetRequiredService<RebusInboxPostgresProbe>();

        public AdjustableTimeProvider Time => (AdjustableTimeProvider)this._provider.GetRequiredService<TimeProvider>();

        public static async Task<InboxDatabase> CreateAsync(int workers = 1, int maxDeliveryAttempts = 1, TimeSpan? retention = null)
        {
            var connectionString = await PostgresFactAttribute.GetConnectionStringAsync();

            // Connect once up front, so a database that is not running fails here with the start command.
            await (await PostgresFactAttribute.OpenConnectionAsync()).DisposeAsync();
            var schema = "bp_test_" + Guid.NewGuid().ToString("N")[..12];
            var network = new InMemNetwork();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<ILoggerProvider>(static sp => new DroppedDeliveryCounter(sp.GetRequiredService<RebusInboxPostgresProbe>()));
            services.AddSingleton<RebusInboxPostgresProbe>();
            services.AddSingleton<TimeProvider>(new AdjustableTimeProvider(Start));
            services.AddSingleton<ITenantAccessor, AsyncLocalTenantAccessor>();
            services.AddMarten(options =>
            {
                options.Connection(connectionString);
                options.DatabaseSchemaName = schema;
                options.AutoCreateSchemaObjects = AutoCreate.All;
                options.Schema.For<InboxWidgetDocument>();
            });
            services.AddBlueprintMartenWithTenancy();
            services.AddMartenIdempotencyStore();
            services.AddMartenMessageInbox();
            services.AddScoped<IRebusTransactionEnlistment, StandInOutbox>();

            if (retention is { } configured)
            {
                services.Configure<RebusInboxOptions>(o => o.Retention = configured);
            }

            services.AddBlueprintRebusConsumer(static _ => { });
            services.AddBlueprintRebus((_, configurer) => configurer
                .Transport(t => t.UseInMemoryTransport(network, InputQueue))
                .Options(o =>
                {
                    o.RetryStrategy(maxDeliveryAttempts: maxDeliveryAttempts);
                    o.SetNumberOfWorkers(workers);
                    o.SetMaxParallelism(workers);
                }));
            services.AddIntegrationTestBlueprintApi();

            var provider = services.BuildServiceProvider();

            // Created before any message, so concurrent deliveries do not race to create them.
            await provider.GetRequiredService<IDocumentStore>().Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            // Marten generates and compiles a document type's storage code the first time a store uses it, and each test has a
            // store of its own. Under a full-solution run that took 17 to 44 seconds, which a delivery that was first to use the
            // types spent inside the tests' 30-second waits. Paid here instead, before anything is timed.
            await using (var warm = provider.GetRequiredService<IDocumentStore>().LightweightSession())
            {
                await warm.LoadAsync<InboxWidgetDocument>("warm-up");
                await warm.LoadAsync<IdempotencyRecord>("warm-up");
                await warm.LoadAsync<MessageInboxEntry>("warm-up");
            }

            provider.GetRequiredService<IntegrationTestBlueprintAppExecutor>();
            provider.StartRebus();

            return new InboxDatabase(connectionString, schema, provider, network);
        }

        /// <summary>
        /// Holds the next two handler runs until both have started, so both deliveries have looked their id up, and found no
        /// record, before either saves.
        /// </summary>
        public void HoldTheNextTwoHandlersUntilBothHaveStarted()
        {
            var barrier = this._barrier = new Barrier(2);
            var arrived = 0;

            this.Probe.OnHandle = () =>
            {
                if (Interlocked.Increment(ref arrived) <= 2 && !barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The other delivery never reached its handler.");
                }
            };
        }

        public Task SendAsync(object message, string messageId)
        {
            return this._provider.GetRequiredService<IBus>().SendLocal(message, new Dictionary<string, string> { [Headers.MessageId] = messageId });
        }

        /// <summary>Sends a marker and waits for it: once it is handled, what was queued before it has been.</summary>
        public async Task SendMarkerAndWaitAsync()
        {
            var markers = this.Probe.Markers;

            await this._provider.GetRequiredService<IBus>().SendLocal(new PostgresInboxMarkerRebusCommand());
            (await this.WaitForAsync(() => this.Probe.Markers > markers))
                .Should().BeTrue("the marker, sent after every delivery the test checks, must have been handled ({0} in the error queue)", this._network.GetCount("error"));
        }

        /// <summary>Waits until <paramref name="condition"/> holds, a delivery fails, or the limit passes.</summary>
        /// <returns>Whether the condition held.</returns>
        public async Task<bool> WaitForAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + _waitLimit;

            while (!condition() && this._network.GetCount("error") == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            return condition();
        }

        public string? ErrorDetails()
        {
            return this._network.GetNextOrNull("error")?.Headers.GetValueOrDefault(Headers.ErrorDetails);
        }

        public Task<int> CleanUpAsync()
        {
            return this._provider.GetServices<IHostedService>().OfType<ExpiredMessageInboxEntryCleanupService>().Single().CleanUpAsync();
        }

        public async Task<IReadOnlyList<string>> WidgetNamesAsync()
        {
            await using var session = this._provider.GetRequiredService<IDocumentStore>().QuerySession();

            var widgets = await session.Query<InboxWidgetDocument>().ToListAsync();

            return widgets.Select(static w => w.Name).ToList();
        }

        public async Task<IReadOnlyList<MessageInboxEntry>> RecordsAsync()
        {
            await using var session = this._provider.GetRequiredService<IDocumentStore>().QuerySession();

            return await session.Query<MessageInboxEntry>().ToListAsync();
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

/// <summary>A widget the inbox tests' handlers store.</summary>
public sealed class InboxWidgetDocument
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>Records what the Postgres inbox tests' handlers did.</summary>
public sealed class RebusInboxPostgresProbe
{
    private int _handled;
    private int _committed;
    private int _markers;
    private int _queries;
    private int _dropped;

    /// <summary>Gets or sets what a handler runs first, to hold it.</summary>
    public Action? OnHandle { get; set; }

    /// <summary>Gets how many times a handler ran.</summary>
    public int Handled => Volatile.Read(ref this._handled);

    /// <summary>Gets how many handler runs were followed by a committed save.</summary>
    public int Committed => Volatile.Read(ref this._committed);

    /// <summary>Gets how many markers were handled.</summary>
    public int Markers => Volatile.Read(ref this._markers);

    /// <summary>Gets how many deliveries the inbox dropped, counted from its log.</summary>
    public int Dropped => Volatile.Read(ref this._dropped);

    /// <summary>Records a dropped delivery.</summary>
    public void RecordDropped()
    {
        Interlocked.Increment(ref this._dropped);
    }

    /// <summary>Gets how many times a resource event's self query ran.</summary>
    public int Queries => Volatile.Read(ref this._queries);

    /// <summary>Gets or sets what a self query awaits first.</summary>
    public Func<Task>? OnQuery { get; set; }

    /// <summary>Records a self query, after awaiting <see cref="OnQuery"/>.</summary>
    /// <returns>A task that completes once the query is recorded.</returns>
    public async Task RecordQueryAsync()
    {
        if (this.OnQuery is { } onQuery)
        {
            await onQuery();
        }

        Interlocked.Increment(ref this._queries);
    }

    /// <summary>Records a handler run.</summary>
    public void RecordHandled()
    {
        Interlocked.Increment(ref this._handled);
    }

    /// <summary>Records a committed save.</summary>
    public void RecordCommitted()
    {
        Interlocked.Increment(ref this._committed);
    }

    /// <summary>Records a marker.</summary>
    public void RecordMarker()
    {
        Interlocked.Increment(ref this._markers);
    }

    /// <summary>Stores a widget named <paramref name="name"/> in <paramref name="session"/>, after <see cref="OnHandle"/>.</summary>
    /// <param name="session">The handler's session.</param>
    /// <param name="name">The widget's name.</param>
    /// <param name="id">The widget's id, or <see langword="null"/> for a new one.</param>
    public void Handle(IDocumentSession session, string name, string? id = null)
    {
        this.OnHandle?.Invoke();
        this.RecordHandled();

        session.Store(new InboxWidgetDocument { Id = id ?? Guid.NewGuid().ToString(), Name = name });
        session.Listeners.Add(new CommittedListener(this));
    }

    private sealed class CommittedListener(RebusInboxPostgresProbe probe) : DocumentSessionListenerBase
    {
        public override Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        {
            probe.RecordCommitted();

            return Task.CompletedTask;
        }
    }
}

/// <summary>A message in the inbox whose handler stores a widget.</summary>
public partial class PostgresInboxRebusCommand : ICommand
{
    public string Name { get; set; } = string.Empty;

    public static void Handle(PostgresInboxRebusCommand operation, IDocumentSession session, RebusInboxPostgresProbe probe)
    {
        probe.Handle(session, operation.Name);
    }
}

/// <summary>A message in the inbox whose handler stores a widget, and whose refused save is rerun.</summary>
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class RetryingPostgresInboxRebusCommand : ICommand
{
    public string Name { get; set; } = string.Empty;

    public static void Handle(RetryingPostgresInboxRebusCommand operation, IDocumentSession session, RebusInboxPostgresProbe probe)
    {
        probe.Handle(session, operation.Name);
    }
}

/// <summary>A message sent after others, to know that they have been handled or dropped.</summary>
[NoRebusInbox]
public partial class PostgresInboxMarkerRebusCommand : ICommand
{
    public static void Handle(PostgresInboxMarkerRebusCommand operation, RebusInboxPostgresProbe probe)
    {
        probe.RecordMarker();
    }
}

/// <summary>
/// A message in the inbox with an idempotency key property, so its pipeline reruns a refused save without naming
/// <c>[RetryOn]</c> (#216). A message carries no key, which is optional, so only the implied rerun is in play.
/// </summary>
public partial class KeyedPostgresInboxRebusCommand : ICommand
{
    /// <summary>Gets or sets the idempotency key, which a message leaves unset.</summary>
    [IdempotencyKey]
    public IdempotencyKey? IdempotencyKey { get; set; }

    public string Name { get; set; } = string.Empty;

    public static void Handle(KeyedPostgresInboxRebusCommand operation, IDocumentSession session, RebusInboxPostgresProbe probe)
    {
        probe.Handle(session, operation.Name);
    }
}

/// <summary>A widget as a resource, loaded by <see cref="GetInboxWidgetQuery"/>.</summary>
public partial class InboxWidgetApiResource : ApiResource
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>Loads a widget <see cref="ResourceEventPostgresInboxRebusCommand"/> stored: its event's self query.</summary>
/// <remarks>
/// It has no link: a linked query's pipeline reads the HTTP route before it checks for nesting, so as the self query of an
/// operation delivered as a message, with no HTTP context, it fails.
/// </remarks>
[AllowAnonymous]
public partial class GetInboxWidgetQuery : IQuery<InboxWidgetApiResource>
{
    /// <summary>Gets or sets the widget's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Handles the query.</summary>
    /// <param name="query">The query.</param>
    /// <param name="session">The scope's session.</param>
    /// <param name="probe">The probe.</param>
    /// <returns>The widget.</returns>
    public static async Task<InboxWidgetApiResource> HandleAsync(GetInboxWidgetQuery query, IDocumentSession session, RebusInboxPostgresProbe probe)
    {
        await probe.RecordQueryAsync();

        var widget = await session.LoadAsync<InboxWidgetDocument>(query.Id) ?? throw new InvalidOperationException($"No widget {query.Id}.");

        return new InboxWidgetApiResource { Id = widget.Id, Name = widget.Name };
    }
}

/// <summary>A message in the inbox whose handler stores a widget and answers with a resource event its self query loads.</summary>
public partial class ResourceEventPostgresInboxRebusCommand : ICommand<ResourceEvent<InboxWidgetApiResource>>
{
    public string Name { get; set; } = string.Empty;

    public static Task<ResourceEvent<InboxWidgetApiResource>> HandleAsync(ResourceEventPostgresInboxRebusCommand operation, IDocumentSession session, RebusInboxPostgresProbe probe)
    {
        var id = Guid.NewGuid().ToString();
        probe.Handle(session, operation.Name, id);

        return Task.FromResult<ResourceEvent<InboxWidgetApiResource>>(new ResourceCreated<InboxWidgetApiResource>(new GetInboxWidgetQuery { Id = id }));
    }
}

/// <summary>Counts the deliveries the inbox drops, from its log event 39, into the probe.</summary>
public sealed class DroppedDeliveryCounter(RebusInboxPostgresProbe probe) : ILoggerProvider
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        return new Counter(probe);
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class Counter(RebusInboxPostgresProbe probe) : ILogger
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
            if (eventId.Name == "RebusInboxDropped")
            {
                probe.RecordDropped();
            }
        }
    }
}
