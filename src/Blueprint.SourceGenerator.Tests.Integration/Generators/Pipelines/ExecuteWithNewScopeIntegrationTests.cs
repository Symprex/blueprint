using AwesomeAssertions;
using Blueprint.Messaging;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Integration tests for programmatic dispatch via <see cref="BlueprintAppExecutor.ExecuteWithNewScopeAsync"/>.
/// </summary>
public class ExecuteWithNewScopeIntegrationTests
{
    [Fact]
    public async Task ExecuteWithNewScopeAsync_creates_scope_and_executes_pipeline()
    {
        // Arrange
        var app = new SampleBlueprintApp();
        var executor = new SampleBlueprintAppExecutor(NullLoggerFactory.Instance, app, NullServiceProvider.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        using var sp = services.BuildServiceProvider();

        var operation = new Blueprint.SourceGenerator.Sample.Contract.Api.GetTemplateQuery { Id = "exec-test" };

        // Act — execute the operation through a new scope
        var result = await executor.ExecuteWithNewScopeAsync(operation, sp);

        // Assert — we expect a result (the handler returns NotFound since there's no real data)
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task A_handler_that_runs_another_command_in_a_new_scope_saves_and_commits_separately_from_its_caller()
    {
        var log = new ScopeLog();
        var app = new IntegrationTestBlueprintApp();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddScoped<ScopeMarker>();
        services.AddScoped<IUnitOfWork, ScopeRecordingUnitOfWork>();
        services.AddScoped<IMessageOutbox, ScopeRecordingOutbox>();
        services.AddSingleton<BlueprintAppExecutor>(sp => new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, app, sp));
        await using var provider = services.BuildServiceProvider();
        var executor = provider.GetRequiredService<BlueprintAppExecutor>();

        await executor.ExecuteWithNewScopeAsync(new ScopedOuterCommand(), provider);

        var outer = log.Entries.Should().ContainSingle(static e => e.What == "outer-handler").Subject.Scope;
        var inner = log.Entries.Should().ContainSingle(static e => e.What == "inner-handler").Subject.Scope;
        inner.Should().NotBe(outer, "the inner command runs in a scope of its own");
        log.Entries.Where(static e => e.What is "save" or "commit").Should().Equal(
            [("save", inner), ("commit", inner), ("save", outer), ("commit", outer)],
            "the inner command saves and commits its own scope's work once, before its caller saves and commits its own once");
    }
}

/// <summary>What the scoped fakes of the test did, in order, and in which scope.</summary>
public sealed class ScopeLog
{
    private int _scopes;

    /// <summary>Gets what happened, in order, with the id of the scope it happened in.</summary>
    public List<(string What, int Scope)> Entries { get; } = [];

    /// <summary>Makes the id of a new scope.</summary>
    /// <returns>The id.</returns>
    public int NextScope()
    {
        return Interlocked.Increment(ref this._scopes);
    }
}

/// <summary>Identifies the scope it is resolved in.</summary>
public sealed class ScopeMarker(ScopeLog log)
{
    /// <summary>Gets the scope's id.</summary>
    public int Id { get; } = log.NextScope();
}

/// <summary>A unit of work that records its saves against the scope it belongs to.</summary>
public sealed class ScopeRecordingUnitOfWork(ScopeLog log, ScopeMarker marker) : IUnitOfWork
{
    /// <inheritdoc />
    public ValueTask BeginAsync(object operation, ApiOperationDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        return default;
    }

    /// <inheritdoc />
    public Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        log.Entries.Add(("save", marker.Id));
        return Task.CompletedTask;
    }
}

/// <summary>An outbox that records its commits against the scope it belongs to.</summary>
public sealed class ScopeRecordingOutbox(ScopeLog log, ScopeMarker marker) : IMessageOutbox
{
    /// <inheritdoc />
    public Task CommitAsync(CancellationToken cancellationToken)
    {
        log.Entries.Add(("commit", marker.Id));
        return Task.CompletedTask;
    }
}

/// <summary>A command that runs another in a new scope from its handler.</summary>
[Blueprint.Model.Attributes.AllowAnonymous]
public partial class ScopedOuterCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The context the command runs in.</param>
    /// <returns>A task that completes when the inner command has run.</returns>
    public static async Task HandleAsync(ScopedOuterCommand operation, ApiOperationContext context)
    {
        context.ServiceProvider.GetRequiredService<ScopeLog>().Entries.Add(("outer-handler", context.ServiceProvider.GetRequiredService<ScopeMarker>().Id));

        var executor = context.ServiceProvider.GetRequiredService<BlueprintAppExecutor>();
        await executor.ExecuteWithNewScopeAsync(new ScopedInnerCommand(), context.ServiceProvider);
    }
}

/// <summary>The command <see cref="ScopedOuterCommand"/> runs in a new scope.</summary>
[Blueprint.Model.Attributes.AllowAnonymous]
public partial class ScopedInnerCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The context the command runs in.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(ScopedInnerCommand operation, ApiOperationContext context)
    {
        context.ServiceProvider.GetRequiredService<ScopeLog>().Entries.Add(("inner-handler", context.ServiceProvider.GetRequiredService<ScopeMarker>().Id));

        return Task.CompletedTask;
    }
}
