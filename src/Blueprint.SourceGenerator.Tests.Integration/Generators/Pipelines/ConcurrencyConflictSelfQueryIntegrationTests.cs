using System.Net;
using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// A command whose resource event has a self query saves its unit of work before the query runs, so the query reads what
/// it wrote. That save used to be made inside the self query's best-effort catch, which swallowed its conflict, so the
/// command succeeded when its later save went through (PR #198 review). A concurrency conflict there is the operation's 409 too.
/// </summary>
public class ConcurrencyConflictSelfQueryIntegrationTests
{
    [Theory]
    [InlineData(typeof(LegacySelfQueryConcurrencyConflictCommand), "self_query_widget_conflict")]
    [InlineData(typeof(DeferredSelfQueryConcurrencyConflictCommand), "self_query_widget_conflict")]
    [InlineData(typeof(DeferredSelfQueryDefaultConcurrencyConflictCommand), "concurrency-conflict")]
    public async Task A_concurrency_conflict_before_the_self_query_is_answered_with_the_operations_409(Type operationType, string expectedType)
    {
        await using var provider = BuildProvider();
        using var scope = provider.CreateScope();
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(operationType), CancellationToken.None)
        {
            SkipAuthorisation = true,
        };

        var result = await provider.GetRequiredService<BlueprintAppExecutor>().GetPipeline(operationType).ExecuteAsync(context);

        var problem = result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Subject;
        problem.HttpStatus.Should().Be(409);
        problem.Type.Should().Be(expectedType);
        problem.InnerException.Should().BeOfType<ConcurrencyConflictException>();
    }

    [Theory]
    [InlineData(typeof(LegacySelfQueryConcurrencyConflictCommand))]
    [InlineData(typeof(DeferredSelfQueryConcurrencyConflictCommand))]
    public async Task Any_other_failure_of_the_save_before_the_self_query_fails_the_operation(Type operationType)
    {
        // A transient failure of that save, a dropped connection, used to be swallowed with the self query's own failures,
        // so the command carried on and its success hung on its later save, and [RetryOn("transient-db")] never saw it.
        await using var provider = BuildProvider(new TimeoutException("the connection's"));
        using var scope = provider.CreateScope();
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(operationType), CancellationToken.None)
        {
            SkipAuthorisation = true,
        };

        var result = await provider.GetRequiredService<BlueprintAppExecutor>().GetPipeline(operationType).ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<TimeoutException>();
    }

    private static ServiceProvider BuildProvider(Exception? firstSaveFailure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IntegrationTestBlueprintApp>();
        services.AddSingleton<BlueprintAppExecutor>(static sp =>
            new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, sp.GetRequiredService<IntegrationTestBlueprintApp>(), sp));
        services.AddScoped<IUnitOfWork>(_ => new FirstSaveFailsUnitOfWork(
            firstSaveFailure ?? new ConcurrencyConflictException("conflict", new InvalidOperationException("the store's own"))));

        return services.BuildServiceProvider();
    }

    /// <summary>Fails the first save as it is told, a concurrency conflict as another request writing first would, and lets any later one through.</summary>
    private sealed class FirstSaveFailsUnitOfWork(Exception failure) : IUnitOfWork
    {
        private int _saves;

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return ++this._saves == 1
                ? Task.FromException(failure)
                : Task.CompletedTask;
        }
    }
}

/// <summary>A command returning a legacy resource event with a self query, naming its own error for a concurrency conflict.</summary>
[ConcurrencyConflictError(nameof(Conflict))]
public partial class LegacySelfQueryConcurrencyConflictCommand : ICommand<ResourceEvent<SelfQueryTestApiResource>>
{
    /// <summary>The widget was changed by another request.</summary>
    public static readonly ApiExceptionFactory Conflict = new("Widget conflict", "self_query_widget_conflict", HttpStatusCode.Conflict);

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>An updated event left to its self query.</returns>
    public static ResourceEvent<SelfQueryTestApiResource> Handle(LegacySelfQueryConcurrencyConflictCommand operation)
    {
        return new ResourceEvent<SelfQueryTestApiResource>(
            ResourceEventChangeType.Updated,
            "updated",
            new GetSelfQueryTestResourceQuery { Id = "test-42" });
    }
}

/// <summary>A command returning a deferred resource event, naming its own error for a concurrency conflict.</summary>
[ConcurrencyConflictError(nameof(Conflict))]
public partial class DeferredSelfQueryConcurrencyConflictCommand : ICommand<DeferredResourceEventResult<SelfQueryTestApiResource>>
{
    /// <summary>The widget was changed by another request.</summary>
    public static readonly ApiExceptionFactory Conflict = new("Widget conflict", "self_query_widget_conflict", HttpStatusCode.Conflict);

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>A deferred event left to its self query.</returns>
    public static DeferredResourceEventResult<SelfQueryTestApiResource> Handle(DeferredSelfQueryConcurrencyConflictCommand operation)
    {
        return new SelfQueryTestResourceEvents.Created(new GetSelfQueryTestResourceQuery { Id = "test-42" });
    }
}

/// <summary>A command returning a deferred resource event, naming no error for a concurrency conflict.</summary>
public partial class DeferredSelfQueryDefaultConcurrencyConflictCommand : ICommand<DeferredResourceEventResult<SelfQueryTestApiResource>>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>A deferred event left to its self query.</returns>
    public static DeferredResourceEventResult<SelfQueryTestApiResource> Handle(DeferredSelfQueryDefaultConcurrencyConflictCommand operation)
    {
        return new SelfQueryTestResourceEvents.Created(new GetSelfQueryTestResourceQuery { Id = "test-42" });
    }
}
