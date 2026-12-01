using Blueprint.Model;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #205: a host that starts with an operation whose <c>[RetryOn]</c> names a policy no one registered fails as it
/// starts, naming the policy and the operations, rather than run those operations without their reruns. The operations
/// here are plain types in a hand-built app: a generated operation naming an unknown policy would fail every executor
/// built in this assembly.
/// </summary>
public class RetryPolicyStartupTests
{
    [Fact]
    public async Task A_host_whose_operation_names_an_unregistered_policy_fails_to_start_naming_both()
    {
        using var provider = Build(AppOf(typeof(NamesUnknownPolicy)));

        var act = () => StartAsync(provider);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*not registered*[RetryOn(\"no-such-policy\")] on NamesUnknownPolicy*AddRetryPolicy*");
    }

    [Fact]
    public async Task A_host_whose_policies_are_all_built_in_or_registered_starts()
    {
        using var provider = Build(
            AppOf(typeof(NamesBuiltInPolicy), typeof(NamesRegisteredPolicy)),
            static b => b.AddRetryPolicy("flaky", static p => p.On<IOException>()));

        var act = () => StartAsync(provider);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_operation_that_names_two_policies_is_reported_for_the_unregistered_one_only()
    {
        using var provider = Build(AppOf(typeof(NamesBuiltInThenUnknownPolicy)));

        var act = () => StartAsync(provider);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("[RetryOn(\"second-unknown\")] on NamesBuiltInThenUnknownPolicy");
        message.Should().NotContain("db-concurrency-conflict\")]");
    }

    [Fact]
    public async Task A_null_policy_name_is_reported_rather_than_looked_up()
    {
        // The generator refuses one (BPP008), but a type compiled elsewhere may carry it, and the registry's lookup throws
        // ArgumentNullException for it, which would hide the operation that names it.
        using var provider = Build(AppOf(typeof(NamesNullPolicy)));

        var act = () => StartAsync(provider);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not registered*on NamesNullPolicy*");
    }

    [Fact]
    public async Task Twelve_operations_naming_unregistered_policies_are_listed_ten_then_and_two_more()
    {
        // Ordered by operation name, so the last two are the ones left out.
        using var provider = Build(AppOf(NumberedOperations(12)));

        var act = () => StartAsync(provider);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("on Op01").And.Contain("on Op10").And.Contain(" and 2 more");
        message.Should().NotContain("Op11").And.NotContain("Op12");
    }

    [Fact]
    public async Task Eleven_operations_naming_unregistered_policies_are_listed_and_one_more()
    {
        using var provider = Build(AppOf(NumberedOperations(11)));

        var act = () => StartAsync(provider);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("* and 1 more*");
    }

    [Fact]
    public async Task Ten_operations_naming_unregistered_policies_are_all_listed()
    {
        using var provider = Build(AppOf(NumberedOperations(10)));

        var act = () => StartAsync(provider);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("on Op10").And.NotContain(" more");
    }

    [Fact]
    public async Task A_registry_that_cannot_be_built_fails_the_host_start()
    {
        // The registry is made when first resolved, which the validator does at start, so a duplicate name is a startup error
        // even for an app none of whose operations is retried.
        using var provider = Build(
            AppOf(),
            static b =>
            {
                b.AddRetryPolicy("flaky", static p => p.On<IOException>());
                b.AddRetryPolicy("flaky", static p => p.On<TimeoutException>());
            });

        var act = () => StartAsync(provider);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*\"flaky\"*registered more than once*");
    }

    [Fact]
    public void The_pipelines_message_for_one_operation_is_the_validators_format_for_that_operation()
    {
        RetryPolicyErrors.NotRegistered([("no-such-policy", "SomeOperation")])
            .Should().StartWith("A retry policy that [RetryOn] names is not registered: [RetryOn(\"no-such-policy\")] on SomeOperation.");
    }

    private static Type[] NumberedOperations(int count)
    {
        Type[] all =
        [
            typeof(Op01), typeof(Op02), typeof(Op03), typeof(Op04), typeof(Op05), typeof(Op06),
            typeof(Op07), typeof(Op08), typeof(Op09), typeof(Op10), typeof(Op11), typeof(Op12),
        ];

        return all.Take(count).ToArray();
    }

    private static BlueprintApp AppOf(params Type[] operationTypes)
    {
        var app = new BlueprintApp();

        foreach (var type in operationTypes)
        {
            app.Register(new ApiOperationDescriptor(type, type.Name, "test"));
        }

        return app;
    }

    private static ServiceProvider Build(BlueprintApp app, Action<BlueprintServiceBuilder>? configure = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(configure);

        // The last registration of BlueprintApp is the one the validator is given.
        services.AddSingleton(app);

        return services.BuildServiceProvider();
    }

    private static async Task StartAsync(ServiceProvider provider)
    {
        foreach (var hosted in provider.GetServices<IHostedService>())
        {
            await hosted.StartAsync(CancellationToken.None);
        }
    }

    [RetryOn("no-such-policy")]
    private sealed class NamesUnknownPolicy;

    [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
    private sealed class NamesBuiltInPolicy;

    [RetryOn("flaky")]
    private sealed class NamesRegisteredPolicy;

    [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
    [RetryOn("second-unknown")]
    private sealed class NamesBuiltInThenUnknownPolicy;

    [RetryOn(null!)]
    private sealed class NamesNullPolicy;

    [RetryOn("p1")]
    private sealed class Op01;

    [RetryOn("p2")]
    private sealed class Op02;

    [RetryOn("p3")]
    private sealed class Op03;

    [RetryOn("p4")]
    private sealed class Op04;

    [RetryOn("p5")]
    private sealed class Op05;

    [RetryOn("p6")]
    private sealed class Op06;

    [RetryOn("p7")]
    private sealed class Op07;

    [RetryOn("p8")]
    private sealed class Op08;

    [RetryOn("p9")]
    private sealed class Op09;

    [RetryOn("p10")]
    private sealed class Op10;

    [RetryOn("p11")]
    private sealed class Op11;

    [RetryOn("p12")]
    private sealed class Op12;
}
