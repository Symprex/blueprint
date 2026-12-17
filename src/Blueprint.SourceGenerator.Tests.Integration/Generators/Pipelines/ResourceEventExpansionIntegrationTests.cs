using AwesomeAssertions;
using Blueprint.Auditing;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Expansion;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Proves that the generated expansion stage expands the <c>Expandable&lt;T&gt;</c> properties of a
/// <see cref="ResourceEvent{TResource}"/>'s data as legacy Blueprint's <c>ResourceExpandMiddleware</c> did.
/// </summary>
/// <remarks>
/// <para>
/// Legacy wrapped a handler's <see cref="ResourceEvent"/> in an <c>OkResult</c>, walked the event's own properties, and
/// passed the event itself to the expander as <c>response</c>. So a property path is rooted at the event
/// (<c>Data.Department</c>), and Signature365's <c>AzureAdGroupApiResourceExpander</c> finds its add-on through
/// <c>response is ResourceEvent&lt;Microsoft365AddOnApiResource&gt;</c>.
/// </para>
/// </remarks>
public class ResourceEventExpansionIntegrationTests
{
    /// <summary>Which step after the commit, if any, fails.</summary>
    public enum FailingAfterTheCommit
    {
        None,
        Flush,
        Expansion,
    }

    [Fact]
    public async Task When_resource_event_data_has_an_always_expand_property_then_it_is_expanded_with_the_event_as_the_response()
    {
        var (context, pipeline, expander) = Create<UpdateAlwaysExpandEmployeeCommand>(new DefaultHttpContext());

        var result = await pipeline.ExecuteAsync(context);

        var resourceEvent = result.Should().BeOfType<ResourceEvent<AlwaysExpandTestEmployee>>().Subject;
        resourceEvent.Data!.Department.Value.Should().NotBeNull("[AlwaysExpand] on the event's data must be expanded");
        expander.Responses.Should().ContainSingle()
            .Which.Should().BeSameAs(resourceEvent, "legacy passed the event itself as the expander's response");
    }

    [Fact]
    public async Task When_expand_names_the_property_under_Data_then_the_resource_events_data_is_expanded()
    {
        var (context, pipeline, expander) = Create<UpdateExpandableEmployeeCommand>(HttpContextWithExpand("Data.Department"));

        var result = await pipeline.ExecuteAsync(context);

        var resourceEvent = result.Should().BeOfType<ResourceEvent<ExpandableTestEmployee>>().Subject;
        resourceEvent.Data!.Department.Value.Should().NotBeNull();
        expander.Responses.Should().ContainSingle().Which.Should().BeSameAs(resourceEvent);
    }

    [Fact]
    public async Task When_expand_names_the_property_without_the_Data_prefix_then_it_is_not_expanded()
    {
        // The path is rooted at the event, as legacy's property walker rooted it.
        var (context, pipeline, expander) = Create<UpdateExpandableEmployeeCommand>(HttpContextWithExpand("Department"));

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<ResourceEvent<ExpandableTestEmployee>>()
            .Which.Data!.Department.Value.Should().BeNull();
        expander.Responses.Should().BeEmpty();
    }

    [Fact]
    public async Task When_a_handler_returns_an_event_another_execution_expanded_then_its_own_pipeline_expands_it_too()
    {
        // Legacy's ResourceExpandMiddleware expanded the data of the event its operation returned whenever that data was
        // there to expand (Signature365 8b40ecc961, Common/Api/ResourceExpandMiddleware.cs:53-84, :110-129), whichever
        // pipeline had made the event.
        var (context, pipeline, expander) = Create<PassOnAlwaysExpandEmployeeEventCommand>(new DefaultHttpContext());

        var result = await pipeline.ExecuteAsync(context);

        var resourceEvent = result.Should().BeOfType<ResourceEvent<AlwaysExpandTestEmployee>>().Subject;
        expander.Responses.Should().HaveCount(2, "the other execution expands its event, and this pipeline the event it hands on");
        expander.Responses[^1].Should().BeSameAs(resourceEvent, "the last is this pipeline's, whose response is the returned event");
    }

    [Fact]
    public async Task An_event_carrying_another_operations_stamp_is_stamped_and_audited_as_the_operation_that_returns_it()
    {
        var sink = new SnapshottingResourceEventAuditSink();
        var (context, pipeline, _) = Create<PassOnAlwaysExpandEmployeeEventCommand>(new DefaultHttpContext(), sink);

        var result = await pipeline.ExecuteAsync(context);

        var resourceEvent = result.Should().BeOfType<ResourceEvent<AlwaysExpandTestEmployee>>().Subject;
        resourceEvent.Operation.Should().BeSameAs(context.Operation, "the other execution stamped the event as its own operation, which this one replaces");
        resourceEvent.Operation.Should().BeOfType<PassOnAlwaysExpandEmployeeEventCommand>();
        sink.OperationTypesWhenRecorded.Should().Equal(
            [typeof(UpdateAlwaysExpandEmployeeCommand), typeof(PassOnAlwaysExpandEmployeeEventCommand)],
            "the other execution audits the event as its operation, and this one as the operation that returns it");
    }

    [Fact]
    public async Task When_a_query_returns_an_event_another_execution_expanded_then_its_own_pipeline_expands_it_too()
    {
        // As above, for a query: legacy's ResourceExpandMiddleware matched every operation (ResourceExpandMiddleware.cs:21-24),
        // queries included.
        var (context, pipeline, expander) = Create<HandOnAlwaysExpandEmployeeEventQuery>(new DefaultHttpContext());

        var result = await pipeline.ExecuteAsync(context);

        var resourceEvent = result.Should().BeOfType<ResourceEvent<AlwaysExpandTestEmployee>>().Subject;
        expander.Responses.Should().HaveCount(2, "the other execution expands its event, and the query's pipeline the event it hands on");
        expander.Responses[^1].Should().BeSameAs(resourceEvent, "the last is the query pipeline's, whose response is the returned event");
    }

    [Fact]
    public async Task When_a_union_declares_a_resource_event_and_a_type_derived_from_it_then_the_event_is_expanded_once()
    {
        // Legacy expanded the one declared response its handler's result was (ResourceExpandMiddleware.cs:55-62). A
        // ResourceUpdated<T> is also a ResourceEvent<T>, so a union of both must not expand it once as each.
        var (context, pipeline, expander) = Create<UpdateAlwaysExpandEmployeeAsEitherEventCommand>(new DefaultHttpContext());

        await pipeline.ExecuteAsync(context);

        expander.Responses.Should().ContainSingle("the event is one member of the union, and expanded as that member only");
    }

    [Fact]
    public async Task When_resource_event_data_is_expanded_then_the_resource_event_audit_sink_was_given_it_as_committed_before_its_expansion()
    {
        // Legacy expanded an event before auditing it (Signature365 8b40ecc961, Portal/.../
        // AzureAdOauthReturnCommandExecutorPipeline.cs:142-149), and the sink used to be given it expanded too. It is
        // audited at the commit now, before the expansion, so that a failure after the commit cannot leave it unaudited.
        // The sink copies the value out when it is called, because the pipeline goes on to mutate the same event object.
        var sink = new SnapshottingResourceEventAuditSink();
        var (context, pipeline, _) = Create<UpdateAlwaysExpandEmployeeCommand>(new DefaultHttpContext(), sink);

        var result = await pipeline.ExecuteAsync(context);

        sink.DepartmentNamesWhenRecorded.Should().Equal(
            ["(not expanded)"],
            "the event is audited once, as committed, before its [AlwaysExpand] data is expanded");
        result.Should().BeOfType<ResourceEvent<AlwaysExpandTestEmployee>>()
            .Which.Data!.Department.Value!.Name.Should().Be("Engineering", "the event is still answered expanded");
    }

    [Theory]
    [InlineData(FailingAfterTheCommit.Flush)]
    [InlineData(FailingAfterTheCommit.Expansion)]
    public async Task When_a_step_after_the_commit_fails_then_the_resource_event_has_been_audited(FailingAfterTheCommit failing)
    {
        // The audit used to come last, after the background task flush and the expansion, so either failing left the
        // committed change unaudited
        var sink = new SnapshottingResourceEventAuditSink();
        var (context, pipeline, _) = Create<UpdateAlwaysExpandEmployeeCommand>(new DefaultHttpContext(), sink, failing);

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Message.Should().Be($"The {failing} failed");
        sink.DepartmentNamesWhenRecorded.Should().Equal(["(not expanded)"]);
    }

    private static (ApiOperationContext Context, IOperationExecutorPipeline Pipeline, TestDepartmentExpander Expander) Create<TOperation>(
        HttpContext httpContext,
        IResourceEventAuditSink? resourceEventAuditSink = null,
        FailingAfterTheCommit failing = FailingAfterTheCommit.None)
        where TOperation : IOperation
    {
        var app = new IntegrationTestBlueprintApp();
        var expander = new TestDepartmentExpander
        {
            Failure = failing == FailingAfterTheCommit.Expansion ? new InvalidOperationException($"The {failing} failed") : null,
        };
        var serviceProvider = new ExpansionServiceProvider(
            expander,
            resourceEventAuditSink,
            failing == FailingAfterTheCommit.Flush ? new FailingScheduler() : null);
        var executor = new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, app, serviceProvider);
        serviceProvider.Executor = executor;

        var context = new ApiOperationContext(serviceProvider, app, app.FindOperation(typeof(TOperation)), CancellationToken.None)
        {
            SkipAuthorisation = true,
            HttpContext = httpContext,
        };

        return (context, executor.GetPipeline(typeof(TOperation)), expander);
    }

    private static DefaultHttpContext HttpContextWithExpand(string path)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString($"?expand={path}");

        return httpContext;
    }

    private sealed class ExpansionServiceProvider(
        IResourceExpander expander,
        IResourceEventAuditSink? resourceEventAuditSink,
        IBackgroundTaskScheduler? scheduler) : IServiceProvider
    {
        public BlueprintAppExecutor? Executor { get; set; }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IEnumerable<IResourceExpander>))
            {
                return new[] { expander };
            }

            if (serviceType == typeof(IResourceEventAuditSink))
            {
                return resourceEventAuditSink;
            }

            if (serviceType == typeof(IBackgroundTaskScheduler))
            {
                return scheduler;
            }

            if (serviceType == typeof(Microsoft.Extensions.DependencyInjection.IServiceScopeFactory))
            {
                return new SameProviderScopeFactory(this);
            }

            return serviceType == typeof(BlueprintAppExecutor) ? this.Executor : null;
        }
    }

    /// <summary>Makes a scope whose services are this provider's, so <c>ExecuteWithNewScopeAsync</c> reaches the same expander.</summary>
    private sealed class SameProviderScopeFactory(IServiceProvider provider) : Microsoft.Extensions.DependencyInjection.IServiceScopeFactory
    {
        public Microsoft.Extensions.DependencyInjection.IServiceScope CreateScope()
        {
            return new Scope(provider);
        }

        private sealed class Scope(IServiceProvider provider) : Microsoft.Extensions.DependencyInjection.IServiceScope
        {
            public IServiceProvider ServiceProvider => provider;

            public void Dispose()
            {
            }
        }
    }

    private sealed class FailingScheduler : IBackgroundTaskScheduler
    {
        public IScheduledBackgroundTask Enqueue(IBackgroundTask task)
        {
            throw new NotSupportedException();
        }

        public IScheduledBackgroundTask Schedule(IBackgroundTask task, TimeSpan delay)
        {
            throw new NotSupportedException();
        }

        public ValueTask RunNowAsync()
        {
            return ValueTask.FromException(new InvalidOperationException($"The {FailingAfterTheCommit.Flush} failed"));
        }
    }

    /// <summary>
    /// Records, for each event it is given, the name of the department its data holds at that moment: a copy, not the
    /// event, which the pipeline may still change after the sink has returned.
    /// </summary>
    private sealed class SnapshottingResourceEventAuditSink : IResourceEventAuditSink
    {
        public List<string> DepartmentNamesWhenRecorded { get; } = [];

        public List<Type> OperationTypesWhenRecorded { get; } = [];

        public Task RecordAsync(string eventId, string resourceId, OperationResult handlerResult, ApiOperationContext context, CancellationToken cancellationToken)
        {
            if (handlerResult is ResourceEvent<AlwaysExpandTestEmployee> resourceEvent)
            {
                this.OperationTypesWhenRecorded.Add(context.Operation.GetType());
                this.DepartmentNamesWhenRecorded.Add(resourceEvent.Data?.Department.Value?.Name ?? "(not expanded)");
            }

            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// Returns a resource event whose inline data has an <c>[AlwaysExpand]</c> property. It allows anonymous access so that
/// another operation can execute it with no user, as <c>ExecuteWithNewScopeAsync</c> does.
/// </summary>
[Blueprint.Model.Attributes.AllowAnonymous]
public partial class UpdateAlwaysExpandEmployeeCommand : ICommand<ResourceEvent<AlwaysExpandTestEmployee>>
{
    public static ResourceEvent<AlwaysExpandTestEmployee> Handle(UpdateAlwaysExpandEmployeeCommand operation)
    {
        return new ResourceEvent<AlwaysExpandTestEmployee>(
            ResourceEventChangeType.Updated,
            "updated",
            new AlwaysExpandTestEmployee { Department = new Expandable<DepartmentResource>("dept-event") });
    }
}

/// <summary>Returns a resource event whose inline data has a property expanded only on request.</summary>
public partial class UpdateExpandableEmployeeCommand : ICommand<ResourceEvent<ExpandableTestEmployee>>
{
    public static ResourceEvent<ExpandableTestEmployee> Handle(UpdateExpandableEmployeeCommand operation)
    {
        return new ResourceEvent<ExpandableTestEmployee>(
            ResourceEventChangeType.Updated,
            "updated",
            new ExpandableTestEmployee { Department = new Expandable<DepartmentResource>("dept-on-request") });
    }
}

/// <summary>Hands on the event another execution's pipeline returned, whose data that pipeline expanded.</summary>
public partial class PassOnAlwaysExpandEmployeeEventCommand : ICommand<ResourceEvent<AlwaysExpandTestEmployee>>
{
    public static async Task<ResourceEvent<AlwaysExpandTestEmployee>> HandleAsync(PassOnAlwaysExpandEmployeeEventCommand operation, ApiOperationContext context)
    {
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        var other = await executor.ExecuteWithNewScopeAsync(new UpdateAlwaysExpandEmployeeCommand(), context.ServiceProvider);

        return (ResourceEvent<AlwaysExpandTestEmployee>)other;
    }
}

/// <summary>A query that hands on the event a command's pipeline returned, whose data that pipeline expanded.</summary>
public partial class HandOnAlwaysExpandEmployeeEventQuery : IQuery<ResourceEvent<AlwaysExpandTestEmployee>>
{
    public static async Task<ResourceEvent<AlwaysExpandTestEmployee>> HandleAsync(HandOnAlwaysExpandEmployeeEventQuery operation, ApiOperationContext context)
    {
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        var other = await executor.ExecuteWithNewScopeAsync(new UpdateAlwaysExpandEmployeeCommand(), context.ServiceProvider);

        return (ResourceEvent<AlwaysExpandTestEmployee>)other;
    }
}

/// <summary>Returns an updated event from an operation that declares either a resource event or an updated one.</summary>
public partial class UpdateAlwaysExpandEmployeeAsEitherEventCommand
    : ICommand<Results<ResourceEvent<AlwaysExpandTestEmployee>, ResourceUpdated<AlwaysExpandTestEmployee>>>
{
    public static Results<ResourceEvent<AlwaysExpandTestEmployee>, ResourceUpdated<AlwaysExpandTestEmployee>> Handle(UpdateAlwaysExpandEmployeeAsEitherEventCommand operation)
    {
        return new ResourceUpdated<AlwaysExpandTestEmployee>(new AlwaysExpandTestEmployee { Department = new Expandable<DepartmentResource>("dept-either") });
    }
}
