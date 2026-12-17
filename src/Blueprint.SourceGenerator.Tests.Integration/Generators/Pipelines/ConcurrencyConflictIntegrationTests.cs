using System.Net;
using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.SourceGenerator.Tests.Integration.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #197: a concurrency conflict at the unit of work save after a handler used to leave the pipeline as the store's
/// exception, which the caller got as a 500. The generated pipeline answers it with a 409 problem: the operation's own,
/// named with <c>[ConcurrencyConflictError]</c>, or Blueprint's <c>concurrency-conflict</c>.
/// </summary>
public class ConcurrencyConflictIntegrationTests
{
    [Fact]
    public async Task A_concurrency_conflict_of_an_operation_naming_no_error_is_answered_with_blueprints_409()
    {
        var conflict = new ConcurrencyConflictException("conflict", new InvalidOperationException("the store's own"));

        var result = await ExecuteAsync<ConcurrencyConflictDefaultCommand>(ConcurrencyConflictDefaultCommand.Configure(), new ConflictingUnitOfWork(conflict));

        var problem = result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Subject;
        problem.HttpStatus.Should().Be(409);
        problem.Type.Should().Be("concurrency-conflict");
        problem.Title.Should().Be("Concurrency conflict");
        problem.Detail.Should().Be(conflict.Message, "the detail is the conflict's, which says what the caller can do");
        problem.InnerException.Should().BeSameAs(conflict);
    }

    [Fact]
    public async Task A_concurrency_conflict_of_an_operation_naming_its_error_is_answered_with_that_error()
    {
        var conflict = new ConcurrencyConflictException("conflict", new InvalidOperationException("the store's own"));

        var result = await ExecuteAsync<ConcurrencyConflictNamedCommand>(ConcurrencyConflictNamedCommand.Configure(), new ConflictingUnitOfWork(conflict));

        var problem = result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Subject;
        problem.HttpStatus.Should().Be(409);
        problem.Type.Should().Be("widget_concurrent_update");
        problem.Title.Should().Be("Widget changed concurrently");
        problem.InnerException.Should().BeSameAs(conflict);
    }

    [Fact]
    public async Task A_concurrency_conflict_named_by_a_getter_backed_property_is_answered_with_that_error()
    {
        var result = await ExecuteAsync<ConcurrencyConflictGetterCommand>(ConcurrencyConflictGetterCommand.Configure(), new ConflictingUnitOfWork(new ConcurrencyConflictException("conflict", new InvalidOperationException())));

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.Type.Should().Be("widget_claimed");
    }

    [Fact]
    public async Task Any_other_failure_of_the_save_is_not_answered_as_a_conflict()
    {
        var failure = new InvalidOperationException("The database is down.");

        var result = await ExecuteAsync<ConcurrencyConflictNamedCommand>(ConcurrencyConflictNamedCommand.Configure(), new ConflictingUnitOfWork(failure));

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task A_concurrency_conflict_fails_a_command_that_has_already_made_its_resource_event()
    {
        // A conflict at the save of a command returning a resource event was once swallowed, so the command answered with
        // an event for a change the store had refused (PR #198 review).
        var saves = new SaveScript(Conflicts: 1);
        await using var provider = BuildProvider(saves);

        var result = await ExecuteAsync<ConcurrencyConflictResourceEventCommand>(provider);

        var problem = result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Subject;
        problem.HttpStatus.Should().Be(409);
        problem.Type.Should().Be("widget_event_conflict");
        problem.InnerException.Should().BeOfType<ConcurrencyConflictException>();
        saves.Made.Should().Be(1, "nothing saves again after the refused save, so nothing the command wrote is kept");
    }

    [Fact]
    public async Task A_concurrency_conflict_of_a_command_returning_a_resource_event_is_rerun_under_RetryOn()
    {
        var saves = new SaveScript(Conflicts: 1);
        await using var provider = BuildProvider(saves);

        var result = await ExecuteAsync<RetryingResourceEventCommand>(provider);

        result.Should().BeOfType<ResourceUpdated<HrefWidgetApiResource>>().Which.Data!.Id.Should().Be("widget-1");
        saves.Made.Should().Be(2, "the refused attempt saved once, and its rerun once");
    }

    [Fact]
    public async Task A_concurrency_conflict_every_rerun_meets_fails_a_command_returning_a_resource_event()
    {
        var saves = new SaveScript(Conflicts: int.MaxValue);
        await using var provider = BuildProvider(saves);

        var result = await ExecuteAsync<RetryingResourceEventCommand>(provider);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>()
            .Which.InnerException.Should().BeOfType<ConcurrencyConflictException>();
        saves.Made.Should().BeGreaterThan(1, "the conflict was rerun before it was given up on");
    }

    private static async Task<OperationResult> ExecuteAsync<T>(ServiceProvider provider)
        where T : IOperation
    {
        using var scope = provider.CreateScope();
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(typeof(T)), CancellationToken.None)
        {
            SkipAuthorisation = true,
        };

        return await provider.GetRequiredService<BlueprintAppExecutor>().GetPipeline(typeof(T)).ExecuteAsync(context);
    }

    /// <summary>A provider with scopes, which a rerun needs: each attempt has its own, and so its own unit of work.</summary>
    private static ServiceProvider BuildProvider(SaveScript saves)
    {
        var services = new ServiceCollection();
        services.AddSingleton(saves);
        services.AddSingleton<IntegrationTestBlueprintApp>();
        services.AddSingleton<BlueprintAppExecutor>(static sp =>
            new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, sp.GetRequiredService<IntegrationTestBlueprintApp>(), sp));
        services.AddScoped<IUnitOfWork, ScriptedUnitOfWork>();

        return services.BuildServiceProvider();
    }

    private static async Task<OperationResult> ExecuteAsync<T>(ApiOperationDescriptor descriptor, IUnitOfWork unitOfWork)
        where T : IOperation
    {
        var app = new IntegrationTestBlueprintApp();
        var executor = new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, app, NullServiceProvider.Instance);
        var context = new ApiOperationContext(new UnitOfWorkServiceProvider(unitOfWork), app, descriptor, CancellationToken.None)
        {
            SkipAuthorisation = true,
        };

        return await executor.GetPipeline(typeof(T)).ExecuteAsync(context);
    }

    private sealed class ConflictingUnitOfWork(Exception failure) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromException(failure);
        }
    }

    /// <summary>How the saves of every scope go.</summary>
    /// <param name="Conflicts">How many saves, from the first, meet a concurrency conflict.</param>
    private sealed record SaveScript(int Conflicts)
    {
        public int Made { get; set; }
    }

    private sealed class ScriptedUnitOfWork(SaveScript saves) : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return ++saves.Made <= saves.Conflicts
                ? Task.FromException(new ConcurrencyConflictException("conflict", new InvalidOperationException("the store's own")))
                : Task.CompletedTask;
        }
    }

    private sealed class UnitOfWorkServiceProvider(IUnitOfWork unitOfWork) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return serviceType == typeof(IUnitOfWork) ? unitOfWork : null;
        }
    }
}

/// <summary>A command that names no error for a concurrency conflict.</summary>
public partial class ConcurrencyConflictDefaultCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(ConcurrencyConflictDefaultCommand operation)
    {
        return Task.CompletedTask;
    }
}

/// <summary>A command that names its own error, a static field, for a concurrency conflict.</summary>
[ConcurrencyConflictError(nameof(ConcurrentUpdate))]
public partial class ConcurrencyConflictNamedCommand : ICommand
{
    /// <summary>The widget was changed by another request.</summary>
    public static readonly ApiExceptionFactory ConcurrentUpdate = new("Widget changed concurrently", "widget_concurrent_update", HttpStatusCode.Conflict);

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(ConcurrencyConflictNamedCommand operation)
    {
        return Task.CompletedTask;
    }
}

/// <summary>A command that names its own error, a getter-backed property, for a concurrency conflict.</summary>
[ConcurrencyConflictError(nameof(Claimed))]
public partial class ConcurrencyConflictGetterCommand : ICommand
{
    /// <summary>Gets the error for a widget another request claimed first.</summary>
    public static ApiExceptionFactory Claimed => new("Widget claimed", "widget_claimed", HttpStatusCode.Conflict);

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(ConcurrencyConflictGetterCommand operation)
    {
        return Task.CompletedTask;
    }
}

/// <summary>A command returning a legacy resource event, naming its own error for a concurrency conflict.</summary>
[ConcurrencyConflictError(nameof(Conflict))]
public partial class ConcurrencyConflictResourceEventCommand : ICommand<ResourceUpdated<HrefWidgetApiResource>>
{
    /// <summary>The widget was changed by another request.</summary>
    public static readonly ApiExceptionFactory Conflict = new("Widget conflict", "widget_event_conflict", HttpStatusCode.Conflict);

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>An updated event carrying the widget.</returns>
    public static ResourceUpdated<HrefWidgetApiResource> Handle(ConcurrencyConflictResourceEventCommand operation)
    {
        return new ResourceUpdated<HrefWidgetApiResource>(new HrefWidgetApiResource { Id = "widget-1" });
    }
}

/// <summary>A command returning a legacy resource event, rerun when its save meets a concurrency conflict.</summary>
[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
public partial class RetryingResourceEventCommand : ICommand<ResourceUpdated<HrefWidgetApiResource>>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>An updated event carrying the widget.</returns>
    public static ResourceUpdated<HrefWidgetApiResource> Handle(RetryingResourceEventCommand operation)
    {
        return new ResourceUpdated<HrefWidgetApiResource>(new HrefWidgetApiResource { Id = "widget-1" });
    }
}
