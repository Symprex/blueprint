using System.Net;
using Blueprint.Auditing;
using Blueprint.Messaging;
using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Rebus;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Rebus.Bus;
using Rebus.Transport;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #200: an operation with <c>[RetryOn("db-concurrency-conflict")]</c> whose unit of work save is refused is rerun in a fresh scope.
/// What the refused attempt buffered in its scope — its Rebus transaction, its <see cref="IMessageOutbox"/>, its
/// background tasks — is never committed, nothing is audited for it, and after the last rerun the answer is the
/// operation's 409 (ADR 0001).
/// </summary>
public class RetryOnIntegrationTests
{
    [Fact]
    public async Task A_refused_save_is_rerun_in_a_fresh_scope_and_only_the_rerun_commits_its_messages_tasks_and_audit()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Should().Equal(
            "handler in scope 1",
            "save refused in scope 1",
            "handler in scope 2",
            "save in scope 2",
            "outbox commit in scope 2",
            "task flush in scope 2",
            "rebus commit in scope 2",
            "audit");
    }

    [Fact]
    public async Task A_save_refused_on_every_rerun_is_answered_with_the_operations_409_and_commits_nothing()
    {
        await using var provider = BuildProvider(refusals: int.MaxValue);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        var problem = result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Subject;
        problem.HttpStatus.Should().Be(409);
        problem.Type.Should().Be("reference_claimed");
        problem.InnerException.Should().BeOfType<ConcurrencyConflictException>();
        log.Entries.Should().Equal(
            "handler in scope 1",
            "save refused in scope 1",
            "handler in scope 2",
            "save refused in scope 2",
            "handler in scope 3",
            "save refused in scope 3");
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(int.MaxValue, true)]
    [InlineData(int.MaxValue, false)]
    public async Task Each_attempts_scope_is_disposed_and_the_hosts_provider_restored_when_there_is_no_http_response(int refusals, bool observed)
    {
        // With an audit sink the audit observer applies, and the shell disposes the last attempt's scope once it has been told;
        // without one no observer applies, and the retry wrapper disposes it as it returns. The last attempt succeeds, or not.
        await using var provider = BuildProvider(refusals, configure: observed ? null : static services => services.RemoveAll<IAuditSink>());
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        context.ServiceProvider.Should().BeSameAs(hostScope.ServiceProvider);
        log.DisposedScopes.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Outside_a_request_the_audit_sink_is_given_the_services_of_the_attempt_that_succeeded_before_they_are_disposed()
    {
        // Before #241 the sink ran inside the attempt; once it ran after the pipeline returned, it was given the host's
        // services, the attempt's having been disposed and the host's put back before the observers were told
        await using var provider = BuildProvider(refusals: 1, configure: static services => services.AddSingleton<IAuditSink, ScopeReadingAuditSink>());
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Should().Equal(
            "handler in scope 1",
            "save refused in scope 1",
            "handler in scope 2",
            "save in scope 2",
            "outbox commit in scope 2",
            "task flush in scope 2",
            "rebus commit in scope 2",
            "audit in scope 2");
        context.ServiceProvider.Should().BeSameAs(hostScope.ServiceProvider);
        log.DisposedScopes.Should().Equal(1, 2);
    }

    [Fact]
    public async Task A_failure_of_the_observed_shell_itself_is_the_result_and_the_last_attempts_scope_is_still_disposed()
    {
        // A hand-written pipeline that returns no result leaves the shell no completion to tell its observers of
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();
        var pipeline = new NoResultRetryingPipeline(new PipelineServices(provider));

        var result = await pipeline.ExecuteAsync(context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ArgumentNullException>();
        log.Entries.Should().Equal("attempt in scope 1");
        context.ServiceProvider.Should().BeSameAs(hostScope.ServiceProvider);
        log.DisposedScopes.Should().Equal(1);
    }

    [Fact]
    public async Task A_context_executed_again_with_no_observer_applying_has_its_last_attempts_scope_disposed_as_it_returns()
    {
        await using var observed = BuildProvider(refusals: 0);
        await using var unobserved = BuildProvider(refusals: 0, configure: static services => services.RemoveAll<IAuditSink>());
        using var hostScope = observed.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = observed.GetRequiredService<RetryLog>();

        await ExecuteAsync<RetryingEnsureCommand>(observed, context);
        await ExecuteAsync<RetryingEnsureCommand>(unobserved, context);

        // Each attempt runs in a scope of the host's provider, so both are recorded in the observed provider's log
        log.Entries.Should().Equal(
            "handler in scope 1",
            "save in scope 1",
            "outbox commit in scope 1",
            "task flush in scope 1",
            "rebus commit in scope 1",
            "audit",
            "handler in scope 2",
            "save in scope 2",
            "outbox commit in scope 2",
            "task flush in scope 2",
            "rebus commit in scope 2");
        context.ServiceProvider.Should().BeSameAs(hostScope.ServiceProvider);
        log.DisposedScopes.Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outside_a_request_a_failure_disposing_the_last_attempts_scope_is_the_operations_result(bool observed)
    {
        // As it was when the retry wrapper disposed the scope itself, whoever disposes it now
        var failure = new InvalidOperationException("The scope could not be disposed");
        await using var provider = BuildProvider(refusals: 0, configure: observed ? null : static services => services.RemoveAll<IAuditSink>());
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();
        log.DisposeFailure = failure;

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeSameAs(failure);
        context.ServiceProvider.Should().BeSameAs(hostScope.ServiceProvider);
        log.DisposedScopes.Should().Equal(1);
    }

    [Fact]
    public async Task The_last_attempts_scope_stays_the_contexts_until_the_http_response_is_done_with_it()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        context.HttpContext = new DefaultHttpContext();
        var log = provider.GetRequiredService<RetryLog>();

        await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        context.ServiceProvider.Should().NotBeSameAs(hostScope.ServiceProvider);
        context.ServiceProvider.GetRequiredService<RetryProbe>().Scope.Should().Be(2);
        log.DisposedScopes.Should().Equal([1], "the refused attempt's scope is disposed, and the response disposes the last once it has been written");
    }

    [Fact]
    public async Task Any_other_failure_of_the_save_is_not_rerun()
    {
        await using var provider = BuildProvider(refusals: 0, failure: new InvalidOperationException("The database is down."));
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<InvalidOperationException>();
        log.Entries.Should().Equal("handler in scope 1", "save failed in scope 1");
    }

    [Fact]
    public async Task A_refused_save_of_an_operation_without_the_attribute_is_not_rerun()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<NotRetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<NotRetryingEnsureCommand>(provider, context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Which.HttpStatus.Should().Be(409);
        log.Entries.Should().Equal("handler in scope 1", "save refused in scope 1");
    }

    [Fact]
    public async Task A_nested_execution_lets_the_refusal_through_to_its_root_rather_than_rerun_itself()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var root = CreateContext<NotRetryingEnsureCommand>(hostScope.ServiceProvider);
        var nested = root.CreateNested(new RetryingEnsureCommand(), skipAuthorisation: true);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, nested);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Which.Type.Should().Be("reference_claimed");
        log.Entries.Should().Equal("handler in scope 1", "save refused in scope 1");
    }

    [Fact]
    public async Task A_cancelled_operation_is_not_rerun()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        using var cancellation = new CancellationTokenSource();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider, cancellation.Token);
        var log = provider.GetRequiredService<RetryLog>();
        log.OnRefusal = cancellation.Cancel;

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Which.HttpStatus.Should().Be(409);
        log.Entries.Should().Equal("handler in scope 1", "save refused in scope 1");
    }

    [Fact]
    public async Task A_refused_attempts_transaction_is_rolled_back_before_the_rerun_begins_its_own()
    {
        // A unit of work over a relational session opens its transaction in BeginAsync and rolls it back only when its
        // scope disposes it. The first attempt's must not stay open while the rerun runs: its locks would block it.
        await using var provider = BuildProvider(refusals: 1, transactional: true);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Take(7).Should().Equal(
            "begin in scope 1",
            "handler in scope 1",
            "save refused in scope 1",
            "rollback in scope 1",
            "begin in scope 2",
            "handler in scope 2",
            "commit in scope 2");
    }

    [Fact]
    public async Task Each_rerun_loads_the_users_context_again_rather_than_keep_the_refused_attempts()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        context.UserPrincipal = AuthenticatedUser();
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Where(static e => e.StartsWith("user context", StringComparison.Ordinal)).Should().Equal("user context 1", "user context 2");
        context.UserAuthorisationContext!.Id.Should().Be("user 2");
    }

    [Fact]
    public async Task A_user_context_the_host_supplied_is_kept_on_every_rerun()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider);
        var supplied = Substitute.For<Blueprint.Authorization.IUserAuthorisationContext>();
        context.UserPrincipal = AuthenticatedUser();
        context.UserAuthorisationContext = supplied;
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Should().NotContain(static e => e.StartsWith("user context", StringComparison.Ordinal));
        context.UserAuthorisationContext.Should().BeSameAs(supplied);
    }

    [Fact]
    public async Task A_nested_commands_refused_save_that_the_root_returns_is_rerun_from_the_root()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingDispatchCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingDispatchCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Take(5).Should().Equal(
            "root handler in scope 1",
            "handler in scope 1",
            "save refused in scope 1",
            "root handler in scope 2",
            "handler in scope 2");
    }

    [Fact]
    public async Task Over_http_the_rerun_is_bound_from_the_same_body_and_its_scope_is_disposed_once_the_response_is_done()
    {
        var log = new RetryLog { RefusalsLeft = 1 };

        await using var host = await Http.KestrelTestHost.StartAsync(services => services
            .AddSingleton(log)
            .AddScoped<RetryProbe>()
            .AddScoped<ScopeDisposalHook>()
            .AddScoped<IUnitOfWork, ProbeUnitOfWork>());

        using var content = new StringContent("""{"reference":"ref-1"}""", System.Text.Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("api/e2e/retrying-ensure", content);

        response.IsSuccessStatusCode.Should().BeTrue("the server raised: {0}", string.Join(" | ", host.ServerErrors.Select(static e => e.Message)));
        log.Entries.Should().Equal(
            "handler ref-1 in scope 1",
            "save refused in scope 1",
            "handler ref-1 in scope 2",
            "save in scope 2");

        // The server disposes what the response holds once the response has completed, which can be after the client
        // has read it.
        var waited = System.Diagnostics.Stopwatch.StartNew();

        while (!log.DisposedScopes.Contains(2) && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(20);
        }

        log.DisposedScopes.Should().BeEquivalentTo([1, 2], "the refused attempt's scope and the rerun's are each disposed once");
        host.ServerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_cancelled_while_the_refused_attempt_is_rolled_back_is_not_rerun()
    {
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        using var cancellation = new CancellationTokenSource();
        var context = CreateContext<RetryingEnsureCommand>(hostScope.ServiceProvider, cancellation.Token);
        var log = provider.GetRequiredService<RetryLog>();
        log.OnScopeDisposed = cancellation.Cancel;

        var result = await ExecuteAsync<RetryingEnsureCommand>(provider, context);

        result.Should().BeOfType<UnhandledExceptionResult>().Which.Exception.Should().BeOfType<ApiException>().Which.Type.Should().Be("reference_claimed");
        log.Entries.Should().Equal("handler in scope 1", "save refused in scope 1");
    }

    [Fact]
    public async Task Each_attempt_starts_from_the_data_the_host_gave_the_context()
    {
        // The data is shared with nested executions, which keep state in it (a self query's depth), so what a refused
        // attempt wrote there would otherwise carry into the rerun.
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingDataCommand>(hostScope.ServiceProvider);
        context.Data["host"] = "kept";
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingDataCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Where(static e => e.StartsWith("handler", StringComparison.Ordinal)).Should().Equal(
            "handler saw host=kept, mark=none in scope 1",
            "handler saw host=kept, mark=none in scope 2");
    }

    [Fact]
    public async Task Over_http_a_refused_attempts_upstream_response_is_disposed_before_the_rerun()
    {
        // During a request a forward's response is registered for disposal with the response, which a refused attempt's
        // would not reach until the request ended: it would hold its upstream connection through every rerun.
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingProxyCommand>(hostScope.ServiceProvider);
        context.HttpContext = new DefaultHttpContext();
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingProxyCommand>(provider, context);

        result.Should().BeOfType<Blueprint.Http.ProxyResult>();
        log.Entries.Take(4).Should().Equal(
            "proxy handler in scope 1",
            "save refused in scope 1",
            "upstream disposed in scope 1",
            "proxy handler in scope 2");
    }

    [Fact]
    public async Task Over_http_the_request_services_are_each_attempts_own_scope()
    {
        // A handler, or a service through IHttpContextAccessor, that resolves from the request's services must get the
        // instances the pipeline commits: the attempt's, not the request scope's.
        var log = new RetryLog { RefusalsLeft = 1 };

        await using var host = await Http.KestrelTestHost.StartAsync(services => services
            .AddSingleton(log)
            .AddScoped<RetryProbe>()
            .AddScoped<ScopeDisposalHook>()
            .AddScoped<IUnitOfWork, ProbeUnitOfWork>());

        using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("api/e2e/retrying-request-services", content);

        response.IsSuccessStatusCode.Should().BeTrue("the server raised: {0}", string.Join(" | ", host.ServerErrors.Select(static e => e.Message)));
        log.Entries.Where(static e => e.StartsWith("handler", StringComparison.Ordinal)).Should().Equal(
            "handler resolved the attempt's own probe from the request services in scope 1",
            "handler resolved the attempt's own probe from the request services in scope 2");
    }

    [Fact]
    public async Task Over_http_a_nested_executions_upstream_response_is_disposed_before_the_rerun()
    {
        // A nested operation's forward is registered for disposal with the request's response too, on its own context, so
        // the root's retry must find it as well as its own.
        await using var provider = BuildProvider(refusals: 1);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingNestedProxyCommand>(hostScope.ServiceProvider);
        context.HttpContext = new DefaultHttpContext();
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<RetryingNestedProxyCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();

        // Since #204 the nested query leaves its audit and task flush to the root, so nothing of it comes before the refusal.
        log.Entries.Take(4).Should().Equal(
            "root handler in scope 1",
            "save refused in scope 1",
            "nested upstream disposed in scope 1",
            "root handler in scope 2");
    }

    [Fact]
    public async Task A_nested_commands_messages_tasks_audit_and_rebus_sends_are_dropped_with_its_roots_refused_save()
    {
        // Issue #204: a nested command used to commit the outbox and flush the task scheduler it shares with its root,
        // audit itself and complete a Rebus transaction of its own as it returned, before its root saved. Only its
        // part-way save stays.
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<NestingCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();
        log.RefusedSaves.Add(2);

        var result = await ExecuteAsync<NestingCommand>(provider, context);

        result.WasSuccessful.Should().BeFalse();
        log.Entries.Should().Equal(
            "root handler in scope 1",
            "handler in scope 1",
            "save in scope 1",
            "save refused in scope 1");
    }

    [Fact]
    public async Task A_nested_commands_messages_tasks_audit_and_rebus_sends_go_once_after_its_rerun_roots_save()
    {
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingNestingCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();
        log.RefusedSaves.Add(2);

        var result = await ExecuteAsync<RetryingNestingCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Should().Equal(
            "root handler in scope 1",
            "handler in scope 1",
            "save in scope 1",
            "save refused in scope 1",
            "root handler in scope 2",
            "handler in scope 2",
            "save in scope 2",
            "save in scope 2",
            "outbox commit in scope 2",
            "audit nested",
            "task flush in scope 2",
            "rebus commit in scope 2",
            "audit");
    }

    [Fact]
    public async Task A_query_root_commits_the_messages_of_a_command_it_ran_nested_after_its_own_save()
    {
        // A query commits no outbox of its own, so it commits one only when a nested command left it one.
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<DispatchingQuery>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<DispatchingQuery>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Should().Equal(
            "query handler in scope 1",
            "handler in scope 1",
            "save in scope 1",
            "save in scope 1",
            "outbox commit in scope 1",
            "audit nested",
            "task flush in scope 1",
            "rebus commit in scope 1",
            "audit");
    }

    [Fact]
    public async Task A_query_root_that_ran_nothing_nested_commits_no_outbox()
    {
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<NotDispatchingQuery>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<NotDispatchingQuery>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Should().Equal(
            "query handler in scope 1",
            "save in scope 1",
            "task flush in scope 1",
            "rebus commit in scope 1",
            "audit");
    }

    [Fact]
    public async Task A_nested_commands_resource_event_is_audited_once_after_its_rerun_roots_save_and_never_for_the_refused_attempt()
    {
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<RetryingResourceEventNestingCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();
        log.RefusedSaves.Add(2);

        var result = await ExecuteAsync<RetryingResourceEventNestingCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Where(static e => e.StartsWith("save", StringComparison.Ordinal) || e.StartsWith("resource event", StringComparison.Ordinal)).Should().Equal(
            "save in scope 1",
            "save refused in scope 1",
            "save in scope 2",
            "save in scope 2",
            "resource event sink UpdateRetryWidgetCommand",
            "resource event repository UpdateRetryWidgetCommand in scope 2");
    }

    [Fact]
    public async Task Each_nested_command_that_hands_on_a_resource_event_is_audited_as_itself()
    {
        // The root runs ForwardRetryWidgetEventCommand nested, which runs UpdateRetryWidgetCommand nested and returns its event.
        // Each stamps the same event as it returns, so a record deferred to the root must keep what its own stamp gave it.
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<ForwardingRootCommand>(hostScope.ServiceProvider);
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<ForwardingRootCommand>(provider, context);

        result.WasSuccessful.Should().BeTrue();
        log.Entries.Where(static e => e.StartsWith("resource event", StringComparison.Ordinal)).Should().Equal(
            "resource event sink UpdateRetryWidgetCommand",
            "resource event repository UpdateRetryWidgetCommand in scope 1",
            "resource event sink ForwardRetryWidgetEventCommand",
            "resource event repository ForwardRetryWidgetEventCommand in scope 1");
    }

    [Fact]
    public async Task A_query_an_expander_runs_nested_is_audited_and_its_tasks_flushed_once_the_root_has_expanded_its_result()
    {
        // Expansion runs after the root's own task flush, so what a query an expander runs nested leaves the root
        // needs a later drain.
        await using var provider = BuildProvider(refusals: 0);
        using var hostScope = provider.CreateScope();
        var context = CreateContext<GetRetryTeamQuery>(hostScope.ServiceProvider);
        context.HttpContext = new DefaultHttpContext();
        var log = provider.GetRequiredService<RetryLog>();

        var result = await ExecuteAsync<GetRetryTeamQuery>(provider, context);

        result.Should().BeOfType<OkResult<RetryTeamResource>>().Which.Content.Lead.Value.Should().NotBeNull();
        log.Entries.Should().Equal(
            "team handler in scope 1",
            "save in scope 1",
            "task flush in scope 1",
            "rebus commit in scope 1",
            "query handler in scope 1",
            "audit nested",
            "task flush in scope 1",
            "audit");
    }

    private static System.Security.Claims.ClaimsPrincipal AuthenticatedUser()
    {
        return new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", "u-1")], "test"));
    }

    private static ApiOperationContext CreateContext<T>(IServiceProvider services, CancellationToken cancellationToken = default)
        where T : IOperation
    {
        var app = new IntegrationTestBlueprintApp();

        return new ApiOperationContext(services, app, app.FindOperation(typeof(T)), cancellationToken)
        {
            SkipAuthorisation = true,
        };
    }

    private static async Task<OperationResult> ExecuteAsync<T>(IServiceProvider provider, ApiOperationContext context)
    {
        var executor = new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, (IntegrationTestBlueprintApp)context.App, provider);

        return await executor.GetPipeline(typeof(T)).ExecuteAsync(context);
    }

    private static ServiceProvider BuildProvider(int refusals, Exception? failure = null, bool transactional = false, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();

        services.AddSingleton(new RetryLog { RefusalsLeft = refusals, Failure = failure });
        services.AddScoped<RetryProbe>();
        services.AddScoped<ScopeDisposalHook>();

        // The pipeline opens its Rebus transaction only when an IBus is registered; the enlistment stands in for the
        // transport's send callback, which a message sent in the transaction goes out from.
        services.AddSingleton(Substitute.For<IBus>());
        services.AddScoped<IRebusTransactionEnlistment, ProbeEnlistment>();
        if (transactional)
        {
            services.AddScoped<IUnitOfWork, TransactionalUnitOfWork>();
        }
        else
        {
            services.AddScoped<IUnitOfWork, ProbeUnitOfWork>();
        }
        services.AddScoped<IMessageOutbox, ProbeMessageOutbox>();
        services.AddScoped<IBackgroundTaskScheduler, ProbeBackgroundTaskScheduler>();

        // A root singleton, as the pipeline shell resolves it from the root provider.
        services.AddSingleton<IAuditSink, ProbeAuditSink>();
        Blueprint.Auditing.AuditSinkCompletionObserver.Register(services);
        services.AddSingleton<IResourceEventAuditSink, ProbeResourceEventAuditSink>();
        services.AddScoped<Blueprint.Http.IResourceEventAuditRepository, ProbeResourceEventAuditRepository>();
        services.AddSingleton<Blueprint.Runtime.Expansion.IResourceExpander, NestedQueryLeadExpander>();
        services.AddSingleton<Blueprint.Authorization.IUserAuthorisationContextFactory, CountingUserContextFactory>();

        // For a handler that executes a nested operation.
        services.AddSingleton<BlueprintAppExecutor>(static sp => new IntegrationTestBlueprintAppExecutor(NullLoggerFactory.Instance, new IntegrationTestBlueprintApp(), sp));

        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private sealed class ProbeEnlistment(RetryProbe probe) : IRebusTransactionEnlistment
    {
        public ValueTask EnlistAsync(ITransactionContext transactionContext, IServiceProvider services, CancellationToken cancellationToken)
        {
            transactionContext.OnCommit(_ =>
            {
                probe.Add("rebus commit");
                return Task.CompletedTask;
            });

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ProbeUnitOfWork(RetryProbe probe, RetryLog log, ScopeDisposalHook hook) : IUnitOfWork
    {
        private readonly ScopeDisposalHook _hook = hook;

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (log.Failure is { } failure)
            {
                probe.Add("save failed");
                return Task.FromException(failure);
            }

            var save = ++log.Saves;

            if (log.RefusalsLeft > 0 || log.RefusedSaves.Contains(save))
            {
                log.RefusalsLeft = Math.Max(0, log.RefusalsLeft - 1);
                probe.Add("save refused");
                log.OnRefusal?.Invoke();

                return Task.FromException(new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")));
            }

            probe.Add("save");
            return Task.CompletedTask;
        }
    }

    private sealed class TransactionalUnitOfWork(RetryProbe probe, RetryLog log) : IUnitOfWork, IDisposable
    {
        private bool _open;

        public ValueTask BeginAsync(object operation, ApiOperationDescriptor descriptor, CancellationToken cancellationToken = default)
        {
            this._open = true;
            probe.Add("begin");
            return ValueTask.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (log.RefusalsLeft > 0)
            {
                log.RefusalsLeft--;
                probe.Add("save refused");
                return Task.FromException(new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")));
            }

            this._open = false;
            probe.Add("commit");
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (this._open)
            {
                this._open = false;
                probe.Add("rollback");
            }
        }
    }

    /// <summary>Calls <see cref="RetryLog.OnScopeDisposed"/> as its scope is disposed, asynchronously when it can be.</summary>
    private sealed class ScopeDisposalHook(RetryLog log) : IAsyncDisposable, IDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            log.OnScopeDisposed?.Invoke();
        }

        public void Dispose()
        {
            log.OnScopeDisposed?.Invoke();
        }
    }

    private sealed class ProbeMessageOutbox(RetryProbe probe) : IMessageOutbox
    {
        public Task CommitAsync(CancellationToken cancellationToken)
        {
            probe.Add("outbox commit");
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeBackgroundTaskScheduler(RetryProbe probe) : IBackgroundTaskScheduler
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
            probe.Add("task flush");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingUserContextFactory(RetryLog log) : Blueprint.Authorization.IUserAuthorisationContextFactory
    {
        private int _loaded;

        public Task<Blueprint.Authorization.IUserAuthorisationContext?> CreateContextAsync(System.Security.Claims.ClaimsIdentity identity, CancellationToken cancellationToken)
        {
            var loaded = Interlocked.Increment(ref this._loaded);
            log.Entries.Add($"user context {loaded}");

            var userContext = Substitute.For<Blueprint.Authorization.IUserAuthorisationContext>();
            userContext.Id.Returns($"user {loaded}");

            return Task.FromResult<Blueprint.Authorization.IUserAuthorisationContext?>(userContext);
        }
    }

    private sealed class ProbeResourceEventAuditSink(RetryLog log) : IResourceEventAuditSink
    {
        public Task RecordAsync(string eventId, string resourceId, OperationResult handlerResult, ApiOperationContext context, CancellationToken cancellationToken)
        {
            log.Entries.Add($"resource event sink {((Blueprint.Http.ResourceEvent)handlerResult).Operation?.GetType().Name}");
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeResourceEventAuditRepository(RetryProbe probe) : Blueprint.Http.IResourceEventAuditRepository
    {
        public Task<object?> GetCurrentDataAsync(string href, Type resourceType)
        {
            return Task.FromResult<object?>(null);
        }

        public Task AddAsync(Blueprint.Http.ResourceEvent resourceEvent)
        {
            probe.Add($"resource event repository {resourceEvent.Operation?.GetType().Name}");
            return Task.CompletedTask;
        }
    }

    /// <summary>Expands a team's lead by executing a query nested, as an expander that loads through an operation does.</summary>
    private sealed class NestedQueryLeadExpander : Blueprint.Runtime.Expansion.IResourceExpander
    {
        public bool CanExpand(Type type)
        {
            return type == typeof(RetryLeadResource);
        }

        public async ValueTask ExpandAsync(ApiOperationContext context, object response, System.Collections.IEnumerable entities, CancellationToken cancellationToken = default)
        {
            var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
            await executor.ExecuteAsync(context.CreateNested(new NotDispatchingQuery(), skipAuthorisation: true));

            foreach (var entity in entities)
            {
                if (entity is Expandable<RetryLeadResource> expandable)
                {
                    expandable.Value = new RetryLeadResource();
                }
            }
        }
    }

    private sealed class ProbeAuditSink(RetryLog log) : IAuditSink
    {
        public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
        {
            log.Entries.Add(context.IsNested ? "audit nested" : "audit");
            return Task.CompletedTask;
        }
    }

    /// <summary>A hand-written pipeline whose single retried attempt breaks the shell's contract by returning no result.</summary>
    private sealed class NoResultRetryingPipeline(PipelineServices services)
        : OperationExecutorShell(NullLoggerFactory.Instance, "NoResultRetrying", services, suppressActivity: true)
    {
        protected override ValueTask<OperationResult> ExecuteCoreAsync(ApiOperationContext context)
        {
            return PipelineHelpers.ExecuteRetryingAsync(this, context, [], static (_, attemptContext) => ReturnNoResult(attemptContext), this.Logger);
        }

        private static ValueTask<OperationResult> ReturnNoResult(ApiOperationContext attemptContext)
        {
            attemptContext.ServiceProvider.GetRequiredService<RetryProbe>().Add("attempt");
            return new ValueTask<OperationResult>((OperationResult)null!);
        }
    }

    /// <summary>Records the audit through the probe of the scope the context's services are, as a sink that resolves scoped state does.</summary>
    private sealed class ScopeReadingAuditSink : IAuditSink
    {
        public Task RecordAsync(ApiOperationContext context, OperationResult result, CancellationToken cancellationToken)
        {
            context.ServiceProvider.GetRequiredService<RetryProbe>().Add("audit");
            return Task.CompletedTask;
        }
    }
}

/// <summary>What the operations under test did, in order, across every scope they ran in.</summary>
public sealed class RetryLog
{
    private int _scopes;

    /// <summary>Gets the entries, each naming the scope it was made in.</summary>
    public List<string> Entries { get; } = [];

    /// <summary>Gets the numbers of the scopes disposed, in order.</summary>
    public List<int> DisposedScopes { get; } = [];

    /// <summary>Gets or sets how many more saves to refuse.</summary>
    public int RefusalsLeft { get; set; }

    /// <summary>Gets the numbers, from one and across every scope, of the saves to refuse besides those.</summary>
    public HashSet<int> RefusedSaves { get; } = [];

    /// <summary>Gets or sets how many saves have been made, refused ones included.</summary>
    public int Saves { get; set; }

    /// <summary>Gets or sets a failure every save fails with instead.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Gets or sets what to do when a save is refused.</summary>
    public Action? OnRefusal { get; set; }

    /// <summary>Gets or sets what to do when a scope a unit of work was made in is disposed.</summary>
    public Action? OnScopeDisposed { get; set; }

    /// <summary>Gets or sets a failure every probe throws as its scope disposes it.</summary>
    public Exception? DisposeFailure { get; set; }

    /// <summary>Numbers the next scope.</summary>
    /// <returns>The scope's number, from one.</returns>
    public int NextScope()
    {
        return Interlocked.Increment(ref this._scopes);
    }
}

/// <summary>One per scope: records into the <see cref="RetryLog"/> which scope it was made in.</summary>
public sealed class RetryProbe(RetryLog log) : IDisposable
{
    /// <summary>Gets the number of this probe's scope.</summary>
    public int Scope { get; } = log.NextScope();

    /// <summary>Records <paramref name="entry"/> as made in this scope.</summary>
    /// <param name="entry">What happened.</param>
    public void Add(string entry)
    {
        log.Entries.Add($"{entry} in scope {this.Scope}");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        log.DisposedScopes.Add(this.Scope);

        if (log.DisposeFailure is { } failure)
        {
            throw failure;
        }
    }
}

/// <summary>A find-or-create that is rerun twice after a refused save.</summary>
[RetryOn("db-concurrency-conflict", Times = 2)]
[ConcurrencyConflictError(nameof(Claimed))]
public partial class RetryingEnsureCommand : ICommand
{
    /// <summary>Gets the error for a reference another request claimed first.</summary>
    public static ApiExceptionFactory Claimed => new("Reference claimed", "reference_claimed", HttpStatusCode.Conflict);

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(RetryingEnsureCommand operation, RetryProbe probe)
    {
        probe.Add("handler");
        return Task.CompletedTask;
    }
}

/// <summary>The same find-or-create without <c>[RetryOn("db-concurrency-conflict")]</c>.</summary>
public partial class NotRetryingEnsureCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(NotRetryingEnsureCommand operation, RetryProbe probe)
    {
        probe.Add("handler");
        return Task.CompletedTask;
    }
}

/// <summary>A command that is rerun after a refused save and executes <see cref="NotRetryingEnsureCommand"/> nested, returning its result.</summary>
[RetryOn("db-concurrency-conflict", Times = 2)]
public partial class RetryingDispatchCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>The nested command's result.</returns>
    public static async Task<OperationResult> HandleAsync(RetryingDispatchCommand operation, ApiOperationContext context, RetryProbe probe)
    {
        probe.Add("root handler");
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;

        return await executor.ExecuteAsync(context.CreateNested(new NotRetryingEnsureCommand(), skipAuthorisation: true));
    }
}

/// <summary>A command that executes <see cref="NotRetryingEnsureCommand"/> nested and then saves itself.</summary>
public partial class NestingCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(NestingCommand operation, ApiOperationContext context, RetryProbe probe)
    {
        return NestedExecution.RunAsync(context, probe, "root handler");
    }
}

/// <summary><see cref="NestingCommand"/>, rerun twice after a refused save.</summary>
[RetryOn("db-concurrency-conflict", Times = 2)]
public partial class RetryingNestingCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(RetryingNestingCommand operation, ApiOperationContext context, RetryProbe probe)
    {
        return NestedExecution.RunAsync(context, probe, "root handler");
    }
}

/// <summary>A query that executes <see cref="NotRetryingEnsureCommand"/> nested.</summary>
public partial class DispatchingQuery : IQuery<string>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <param name="context">The query's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A value.</returns>
    public static async Task<string> HandleAsync(DispatchingQuery operation, ApiOperationContext context, RetryProbe probe)
    {
        await NestedExecution.RunAsync(context, probe, "query handler");
        return "done";
    }
}

/// <summary>A query that executes nothing nested.</summary>
public partial class NotDispatchingQuery : IQuery<string>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A value.</returns>
    public static string Handle(NotDispatchingQuery operation, RetryProbe probe)
    {
        probe.Add("query handler");
        return "done";
    }
}

/// <summary>Runs <see cref="NotRetryingEnsureCommand"/> nested, as a root's handler would.</summary>
internal static class NestedExecution
{
    /// <summary>Records <paramref name="entry"/>, then executes the nested command and fails if it did.</summary>
    /// <param name="context">The root's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <param name="entry">What to record for the root's handler.</param>
    /// <returns>A task that completes when the nested command has.</returns>
    public static async Task RunAsync(ApiOperationContext context, RetryProbe probe, string entry)
    {
        probe.Add(entry);
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        var nested = await executor.ExecuteAsync(context.CreateNested(new NotRetryingEnsureCommand(), skipAuthorisation: true));

        if (!nested.WasSuccessful)
        {
            throw new InvalidOperationException("The nested command failed.");
        }
    }
}

/// <summary>A widget whose change a command reports as a resource event.</summary>
public class RetryWidget : ApiResource
{
    /// <inheritdoc />
    public override string Object => "retry_widget";
}

/// <summary>A command that reports its change as a resource event.</summary>
public partial class UpdateRetryWidgetCommand : ICommand<Blueprint.Http.ResourceUpdated<RetryWidget>>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>The event.</returns>
    public static Blueprint.Http.ResourceUpdated<RetryWidget> Handle(UpdateRetryWidgetCommand operation)
    {
        return new Blueprint.Http.ResourceUpdated<RetryWidget>(new RetryWidget());
    }
}

/// <summary>A command that runs <see cref="UpdateRetryWidgetCommand"/> nested and hands on its event as its own.</summary>
public partial class ForwardRetryWidgetEventCommand : ICommand<Blueprint.Http.ResourceUpdated<RetryWidget>>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <returns>The nested command's event.</returns>
    public static async Task<Blueprint.Http.ResourceUpdated<RetryWidget>> HandleAsync(ForwardRetryWidgetEventCommand operation, ApiOperationContext context)
    {
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        return (Blueprint.Http.ResourceUpdated<RetryWidget>)await executor.ExecuteAsync(context.CreateNested(new UpdateRetryWidgetCommand(), skipAuthorisation: true));
    }
}

/// <summary>A command that runs <see cref="ForwardRetryWidgetEventCommand"/> nested.</summary>
public partial class ForwardingRootCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <returns>A completed task.</returns>
    public static async Task HandleAsync(ForwardingRootCommand operation, ApiOperationContext context)
    {
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        (await executor.ExecuteAsync(context.CreateNested(new ForwardRetryWidgetEventCommand(), skipAuthorisation: true))).WasSuccessful.Should().BeTrue();
    }
}

/// <summary>A command rerun twice after a refused save, which runs <see cref="UpdateRetryWidgetCommand"/> nested.</summary>
[RetryOn("db-concurrency-conflict", Times = 2)]
public partial class RetryingResourceEventNestingCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <returns>A completed task.</returns>
    public static async Task HandleAsync(RetryingResourceEventNestingCommand operation, ApiOperationContext context)
    {
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        (await executor.ExecuteAsync(context.CreateNested(new UpdateRetryWidgetCommand(), skipAuthorisation: true))).WasSuccessful.Should().BeTrue();
    }
}

/// <summary>A team lead, expanded by an expander that runs a query nested.</summary>
public class RetryLeadResource : ApiResource
{
    /// <inheritdoc />
    public override string Object => "retry_lead";
}

/// <summary>A team whose lead is always expanded.</summary>
public class RetryTeamResource : ApiResource
{
    /// <inheritdoc />
    public override string Object => "retry_team";

    /// <summary>Gets or sets the team's lead.</summary>
    [Blueprint.Model.Attributes.AlwaysExpand]
    public Expandable<RetryLeadResource> Lead { get; set; } = new("lead-1");
}

/// <summary>A query whose result an expander expands by running a query nested.</summary>
public partial class GetRetryTeamQuery : IQuery<RetryTeamResource>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>The team.</returns>
    public static RetryTeamResource Handle(GetRetryTeamQuery operation, RetryProbe probe)
    {
        probe.Add("team handler");
        return new RetryTeamResource();
    }
}

/// <summary>A find-or-create over HTTP that is rerun once after a refused save.</summary>
[Blueprint.Model.Attributes.RootLink("/e2e/retrying-ensure")]
[Blueprint.Model.Attributes.HttpPost]
[Blueprint.Model.Attributes.AllowAnonymous]
[DoNotAudit]
[RetryOn("db-concurrency-conflict")]
public partial class RetryingHttpEnsureCommand : ICommand
{
    /// <summary>Gets or sets the reference to find or create.</summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(RetryingHttpEnsureCommand operation, RetryProbe probe)
    {
        probe.Add($"handler {operation.Reference}");
        return Task.CompletedTask;
    }
}

/// <summary>A command rerun once after a refused save, which reads and writes its context's data.</summary>
[RetryOn("db-concurrency-conflict")]
public partial class RetryingDataCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(RetryingDataCommand operation, ApiOperationContext context, RetryProbe probe)
    {
        var host = context.Data.TryGetValue("host", out var h) ? h : "none";
        var mark = context.Data.TryGetValue("mark", out var m) ? m : "none";
        probe.Add($"handler saw host={host}, mark={mark}");
        context.Data["mark"] = "set by an attempt";
        return Task.CompletedTask;
    }
}

/// <summary>A command rerun once after a refused save, which hands on an upstream response.</summary>
[RetryOn("db-concurrency-conflict")]
public partial class RetryingProxyCommand : ICommand<Blueprint.Http.ProxyResult>
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>An upstream response whose disposal is recorded.</returns>
    public static Blueprint.Http.ProxyResult Handle(RetryingProxyCommand operation, RetryProbe probe)
    {
        probe.Add("proxy handler");

        return new Blueprint.Http.ProxyResult(new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new DisposalRecordingContent(() => probe.Add("upstream disposed")),
        });
    }

    private sealed class DisposalRecordingContent(Action disposed) : System.Net.Http.ByteArrayContent([])
    {
        private bool _disposed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !this._disposed)
            {
                this._disposed = true;
                disposed();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>A command over HTTP, rerun once after a refused save, which resolves from the request's services.</summary>
[Blueprint.Model.Attributes.RootLink("/e2e/retrying-request-services")]
[Blueprint.Model.Attributes.HttpPost]
[Blueprint.Model.Attributes.AllowAnonymous]
[DoNotAudit]
[RetryOn("db-concurrency-conflict")]
public partial class RetryingRequestServicesCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A completed task.</returns>
    public static Task HandleAsync(RetryingRequestServicesCommand operation, ApiOperationContext context, RetryProbe probe)
    {
        var fromRequest = context.HttpContext!.RequestServices.GetRequiredService<RetryProbe>();
        probe.Add(ReferenceEquals(fromRequest, probe)
            ? "handler resolved the attempt's own probe from the request services"
            : $"handler resolved scope {fromRequest.Scope}'s probe from the request services");
        return Task.CompletedTask;
    }
}

/// <summary>A command rerun once after a refused save, which executes <see cref="NestedProxyQuery"/> nested and ignores its result.</summary>
[RetryOn("db-concurrency-conflict")]
public partial class RetryingNestedProxyCommand : ICommand
{
    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <param name="context">The command's context.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>A task that completes when the nested query has.</returns>
    public static async Task HandleAsync(RetryingNestedProxyCommand operation, ApiOperationContext context, RetryProbe probe)
    {
        probe.Add("root handler");
        var executor = (BlueprintAppExecutor)context.ServiceProvider.GetService(typeof(BlueprintAppExecutor))!;
        await executor.ExecuteAsync(context.CreateNested(new NestedProxyQuery(), skipAuthorisation: true));
    }
}

/// <summary>A query that hands on an upstream response whose disposal is recorded.</summary>
public partial class NestedProxyQuery : IQuery<Blueprint.Http.ProxyResult>
{
    /// <summary>Handles the query.</summary>
    /// <param name="operation">The query instance.</param>
    /// <param name="probe">The scope's probe.</param>
    /// <returns>The upstream response.</returns>
    public static Blueprint.Http.ProxyResult Handle(NestedProxyQuery operation, RetryProbe probe)
    {
        return new Blueprint.Http.ProxyResult(new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new DisposalRecordingContent(() => probe.Add("nested upstream disposed")),
        });
    }

    private sealed class DisposalRecordingContent(Action disposed) : System.Net.Http.ByteArrayContent([])
    {
        private bool _disposed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !this._disposed)
            {
                this._disposed = true;
                disposed();
            }

            base.Dispose(disposing);
        }
    }
}
