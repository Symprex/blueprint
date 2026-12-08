using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Marten;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Marten.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #231: a command whose resource event has a self query saves its unit of work before the query runs. That save used
/// to be made inside the self query's best-effort catch, which logged any failure but a concurrency conflict as the self
/// query's and let the operation carry on, so a transient failure never reached <c>[RetryOn]</c>. The save now fails the
/// operation as the pipeline's own save does (<see cref="ConcurrencyConflictSelfQueryIntegrationTests"/>), and is rerun
/// as it is. Only the self query's own failures are best effort.
/// </summary>
public class SelfQuerySaveFailureIntegrationTests
{
    [Fact]
    public async Task A_failure_of_the_self_query_itself_is_logged_and_the_operation_succeeds()
    {
        await using var provider = BuildProvider(new SaveScript());
        using var scope = provider.CreateScope();

        var result = await ExecuteAsync(provider, CreateContext(provider, scope.ServiceProvider, typeof(FailingSelfQueryCommand)));

        result.WasSuccessful.Should().BeTrue();
        result.Should().BeAssignableTo<ResourceEvent>().Which.Data.Should().BeNull();
    }

    [Fact]
    public async Task A_concurrency_conflict_at_the_save_before_the_self_query_is_rerun_under_RetryOn()
    {
        await using var provider = BuildProvider(new SaveScript { FailFirstWith = new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")) });
        using var scope = provider.CreateScope();

        var result = await ExecuteAsync(provider, CreateContext(provider, scope.ServiceProvider, typeof(RetryingSelfQueryCommand)));

        result.WasSuccessful.Should().BeTrue();
        result.Should().BeAssignableTo<ResourceEvent>().Which.Data.Should().BeOfType<SelfQueryTestApiResource>();
        provider.GetRequiredService<SaveScript>().Saves.Should().Be(3, "the refused attempt saved once, and its rerun before its self query and after its handler");
    }

    [Fact]
    public async Task A_transient_failure_of_the_save_before_the_self_query_is_rerun_under_transient_db()
    {
        // Run through the pipeline's own retry loop with the transient-db policy AddBlueprintMarten registers, as
        // TransientDbPostgresTests does, rather than through a generated operation naming transient-db, which would fail
        // every other executor built in this assembly. Each attempt is the command's generated pipeline.
        var shutdown = new MartenCommandException(new NpgsqlCommand("select 1"), new PostgresException("terminating connection", "FATAL", "FATAL", "57P01"));
        var script = new SaveScript { FailFirstWith = shutdown };
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(static _ => { });
        services.AddBlueprintMarten();
        services.AddSingleton(script);
        services.AddScoped<IUnitOfWork, ScriptedUnitOfWork>();
        await using var provider = services.BuildServiceProvider();
        var policies = PipelineHelpers.ResolveRetryPolicies(provider, nameof(LegacySelfQueryConcurrencyConflictCommand), [new RetryPolicyUse(MartenRetryPolicies.TransientDb, 0)]);
        await using var hostScope = provider.CreateAsyncScope();
        var context = CreateContext(provider, hostScope.ServiceProvider, typeof(LegacySelfQueryConcurrencyConflictCommand));
        var attempts = 0;

        var result = await PipelineHelpers.ExecuteRetryingAsync(
            provider,
            context,
            policies,
            (p, c) =>
            {
                attempts++;
                return new ValueTask<OperationResult>(ExecuteAsync(p, c));
            },
            NullLogger.Instance);

        result.WasSuccessful.Should().BeTrue();
        result.Should().BeAssignableTo<ResourceEvent>().Which.Data.Should().BeOfType<SelfQueryTestApiResource>();
        attempts.Should().Be(2);
        script.Saves.Should().Be(3, "the failed attempt saved once, and its rerun before its self query and after its handler");
    }

    private static ApiOperationContext CreateContext(IServiceProvider provider, IServiceProvider services, Type operationType)
    {
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();

        return new ApiOperationContext(services, app, app.FindOperation(operationType), CancellationToken.None)
        {
            SkipAuthorisation = true,
        };
    }

    private static async Task<OperationResult> ExecuteAsync(IServiceProvider provider, ApiOperationContext context)
    {
        return await provider.GetRequiredService<BlueprintAppExecutor>().GetPipeline(context.Descriptor.OperationType).ExecuteAsync(context);
    }

    private static ServiceProvider BuildProvider(SaveScript script)
    {
        var services = new ServiceCollection();
        services.AddSingleton(script);
        services.AddSingleton<IntegrationTestBlueprintApp>();
        services.AddSingleton<BlueprintAppExecutor>(static sp =>
            new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, sp.GetRequiredService<IntegrationTestBlueprintApp>(), sp));
        services.AddScoped<IUnitOfWork, ScriptedUnitOfWork>();

        return services.BuildServiceProvider();
    }

    /// <summary>How the saves of every scope go: the first fails with <see cref="FailFirstWith"/>, when set, and the rest go through.</summary>
    private sealed class SaveScript
    {
        public Exception? FailFirstWith { get; init; }

        public int Saves { get; set; }
    }

    private sealed class ScriptedUnitOfWork(SaveScript script) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return ++script.Saves == 1 && script.FailFirstWith is { } failure
                ? Task.FromException(failure)
                : Task.CompletedTask;
        }
    }
}

/// <summary>A self query whose handler fails.</summary>
public partial class FailingSelfQueryTestResourceQuery : IQuery<SelfQueryTestApiResource>
{
    /// <summary>Handles the query by failing.</summary>
    /// <param name="operation">The query instance.</param>
    /// <returns>Never returns.</returns>
    public static SelfQueryTestApiResource Handle(FailingSelfQueryTestResourceQuery operation)
    {
        throw new InvalidOperationException("The self query failed.");
    }
}

/// <summary>A command returning a legacy resource event whose self query fails.</summary>
public partial class FailingSelfQueryCommand : ICommand<ResourceEvent<SelfQueryTestApiResource>>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>An updated event left to its failing self query.</returns>
    public static ResourceEvent<SelfQueryTestApiResource> Handle(FailingSelfQueryCommand operation)
    {
        return new ResourceEvent<SelfQueryTestApiResource>(ResourceEventChangeType.Updated, "updated", new FailingSelfQueryTestResourceQuery());
    }
}

/// <summary>A command returning a legacy resource event with a self query, rerun when a save meets a concurrency conflict.</summary>
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class RetryingSelfQueryCommand : ICommand<ResourceEvent<SelfQueryTestApiResource>>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>An updated event left to its self query.</returns>
    public static ResourceEvent<SelfQueryTestApiResource> Handle(RetryingSelfQueryCommand operation)
    {
        return new ResourceEvent<SelfQueryTestApiResource>(ResourceEventChangeType.Updated, "updated", new GetSelfQueryTestResourceQuery { Id = "test-42" });
    }
}
