using AwesomeAssertions;
using Blueprint.Marten;
using Blueprint.Marten.Tests.Postgres;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Weasel.Core;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #205, against a real PostgreSQL: the <c>transient-db</c> policy <c>AddBlueprintMarten</c> registers reruns an
/// operation whose unit of work save the server fails with a transient error, in a fresh scope and session, and the rerun
/// commits exactly one document.
/// </summary>
/// <remarks>
/// <para>
/// Run through the pipeline's own resolution and retry loop, as <see cref="RetryPolicyCooldownTests"/> does, rather than
/// through a generated operation naming <c>transient-db</c>: such an operation would fail every other executor built in
/// this assembly, which has no Marten. The attempt uses the attempt scope's Marten session and <see cref="MartenUnitOfWork"/>.
/// </para>
/// <para>
/// The first attempt queues a statement that raises the error, as <c>DO $$ … RAISE EXCEPTION … USING ERRCODE … $$</c>,
/// beside a document store. What Marten 6.4.2 surfaces is recorded in <see cref="Attempts.Failures"/> and asserted below:
/// a <see cref="global::Marten.Exceptions.MartenCommandException"/> for 57P01, and a <see cref="global::Marten.Exceptions.ConcurrentUpdateException"/> for 40001, each with the <see cref="PostgresException"/> as its inner exception,
/// thrown as it is by <see cref="MartenUnitOfWork"/> (not wrapped in a <see cref="ConcurrencyConflictException"/>). Marten
/// does not retry the command itself: the failing statement bumps a sequence, which a rollback does not undo, and the
/// sequence is at 1 after the failure and 1 at the end, so the server ran the failing statement once.
/// </para>
/// <see cref="PostgresFactAttribute"/>s, run against the PostgreSQL the test process starts in Docker, or the one <c>BLUEPRINT_TEST_POSTGRES</c> names.
/// </remarks>
public class TransientDbPostgresTests
{
    private readonly FakeTimeProvider _clock = new();

    [PostgresFact]
    public async Task A_save_the_server_fails_with_a_serialisation_failure_is_rerun_and_commits_one_document()
    {
        // 40001 is not among the SQL states MartenRetryPolicies.IsTransient names: Npgsql 7.0.7 reports it as transient itself.
        await this.AssertRerunOnceAsync("40001", typeof(global::Marten.Exceptions.ConcurrentUpdateException));
    }

    [PostgresFact]
    public async Task A_save_the_server_fails_with_an_administrator_shutdown_is_rerun_and_commits_one_document()
    {
        await this.AssertRerunOnceAsync("57P01", typeof(global::Marten.Exceptions.MartenCommandException));
    }

    private async Task AssertRerunOnceAsync(string sqlState, Type marten)
    {
        await using var database = await TransientDatabase.CreateAsync(this._clock);

        var outcome = await database.RunAsync(sqlState);

        outcome.Thrown.Should().BeNull();
        outcome.Attempts.Runs.Should().Be(2);
        outcome.Attempts.Failures.Should().ContainSingle().Which.GetType().Should().Be(marten);
        outcome.Attempts.Failures[0]
            .InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(sqlState);
        (await database.DocumentsAsync()).Should().Equal("claim");
        (await database.SequenceAsync()).Should().Be(1, "the failing statement ran once: Marten did not retry it");
    }

    /// <summary>A Marten store on a schema of its own, dropped when disposed, and the services of the pipeline's attempts.</summary>
    private sealed class TransientDatabase : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly string _schema;
        private readonly DocumentStore _store;
        private readonly ServiceProvider _provider;
        private readonly FakeTimeProvider _clock;

        private TransientDatabase(string connectionString, string schema, DocumentStore store, ServiceProvider provider, FakeTimeProvider clock)
        {
            this._connectionString = connectionString;
            this._schema = schema;
            this._store = store;
            this._provider = provider;
            this._clock = clock;
        }

        public static async Task<TransientDatabase> CreateAsync(FakeTimeProvider clock)
        {
            var connectionString = await PostgresFactAttribute.GetConnectionStringAsync();
            var schema = "bp_test_" + Guid.NewGuid().ToString("N")[..12];

            var options = new StoreOptions();
            options.Connection(connectionString);
            options.DatabaseSchemaName = schema;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            var store = new DocumentStore(options);

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"create schema {schema}; create sequence {schema}.failing_runs", connection);
                await create.ExecuteNonQueryAsync();
            }

            var services = new ServiceCollection().AddLogging();
            services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(static _ => { });
            services.AddBlueprintMarten();
            services.AddSingleton<IDocumentStore>(store);
            services.AddScoped<IDocumentSession>(_ => store.LightweightSession());
            services.AddSingleton<TimeProvider>(clock);

            return new TransientDatabase(connectionString, schema, store, services.BuildServiceProvider(), clock);
        }

        /// <summary>
        /// Runs an operation naming <c>transient-db</c> whose first attempt stores a document and queues a statement that
        /// fails with <paramref name="sqlState"/>, and whose second stores it and succeeds.
        /// </summary>
        public async Task<Outcome> RunAsync(string sqlState)
        {
            var policies = PipelineHelpers.ResolveRetryPolicies(this._provider, nameof(NotRetryingEnsureCommand), [new RetryPolicyUse(MartenRetryPolicies.TransientDb, 0)]);
            var app = this._provider.GetRequiredService<IntegrationTestBlueprintApp>();
            var attempts = new Attempts(sqlState, this._schema);

            await using var hostScope = this._provider.CreateAsyncScope();
            var context = new ApiOperationContext(hostScope.ServiceProvider, app, app.FindOperation(typeof(NotRetryingEnsureCommand)), CancellationToken.None);

            var run = PipelineHelpers.ExecuteRetryingAsync(attempts, context, policies, static (a, c) => a.RunAsync(c), NullLogger.Instance).AsTask();
            Exception? thrown = null;

            // The cooldown is waited on the fake clock, which nothing else moves: step it past the longest cooldown until
            // the run, whose attempts are real database calls, has finished.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            while (!run.IsCompleted)
            {
                this._clock.Advance(TimeSpan.FromSeconds(1));
                await Task.WhenAny(run, Task.Delay(20, timeout.Token));

                // WhenAny completes when the delay is cancelled too, so the bound is only kept by looking at it here: the loop
                // used to spin past it for as long as the run stalled.
                if (!run.IsCompleted && timeout.IsCancellationRequested)
                {
                    throw new TimeoutException("The run had not finished 60 seconds after it started.");
                }
            }

            try
            {
                await run;
            }
            catch (Exception e)
            {
                thrown = e;
            }

            return new Outcome(attempts, thrown);
        }

        /// <summary>Gets the ids of the documents committed, read in a session of its own.</summary>
        public async Task<IReadOnlyList<string>> DocumentsAsync()
        {
            await using var session = this._store.QuerySession();

            return (await session.Query<RaceClaim>().ToListAsync()).Select(static c => c.Id).Order().ToList();
        }

        /// <summary>Gets how many times the failing statement reached the server, which a rollback does not undo.</summary>
        public async Task<long> SequenceAsync()
        {
            await using var connection = new NpgsqlConnection(this._connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"select last_value from {this._schema}.failing_runs", connection);

            return (long)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await this._provider.DisposeAsync();
            this._store.Dispose();

            await using var connection = new NpgsqlConnection(this._connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"drop schema if exists {this._schema} cascade", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed record Outcome(Attempts Attempts, Exception? Thrown);

    /// <summary>
    /// The handler's runs: the first stores a document and queues a statement that fails with the SQL state, the second
    /// stores the document and succeeds. Each saves through the <see cref="MartenUnitOfWork"/> of its own scope.
    /// </summary>
    private sealed class Attempts(string sqlState, string schema)
    {
        private int _runs;

        public int Runs => this._runs;

        public List<Exception> Failures { get; } = [];

        public async ValueTask<OperationResult> RunAsync(ApiOperationContext context)
        {
            var run = Interlocked.Increment(ref this._runs);
            var session = context.ServiceProvider.GetRequiredService<IDocumentSession>();
            var unitOfWork = context.ServiceProvider.GetRequiredService<IUnitOfWork>();

            session.Store(new RaceClaim { Id = "claim", Owner = $"run {run}" });

            if (run == 1)
            {
                session.QueueSqlCommand($"DO $$ BEGIN PERFORM nextval('{schema}.failing_runs'); RAISE EXCEPTION 'x' USING ERRCODE = '{sqlState}'; END $$");
            }

            try
            {
                await unitOfWork.SaveChangesAsync(context.OperationCancelled);
            }
            catch (Exception e)
            {
                this.Failures.Add(e);

                throw;
            }

            return NoResultOperationResult.Instance;
        }
    }
}
