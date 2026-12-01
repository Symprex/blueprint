using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #205: <c>AddRetryPolicy</c> and a satellite package's <see cref="RetryPolicyRegistration"/> register named retry
/// policies, each name once, built-in names included; <c>ConfigureRetryPolicy</c> changes a registered policy's Times
/// and nothing it matches. A mistake is refused where it is made, or, for one only all the registrations together show,
/// when the registry is made.
/// </summary>
public class RetryPolicyRegistrationTests
{
    [Fact]
    public void A_policy_registered_without_the_builder_is_known_by_its_name()
    {
        // How a satellite package (AddBlueprintMarten) registers its policy, with only the service collection.
        using var provider = Build(static services =>
        {
            services.AddSingleton(new RetryPolicyRegistration("transient-db", static p => p.On<IOException>().Times(2)));
            services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>();
        });

        Registry(provider).TryGet("transient-db", out var policy).Should().BeTrue();
        policy!.Times.Should().Be(2);
    }

    [Fact]
    public void A_policy_registered_with_a_built_in_name_is_refused_rather_than_replace_it()
    {
        // Replacing it would change what db-concurrency-conflict reruns for every operation that names it.
        using var provider = Build(static services => services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
            static b => b.AddRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, static p => p.On<Exception>())));

        var act = () => Registry(provider);

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"db-concurrency-conflict\"*built in*ConfigureRetryPolicy*");
    }

    [Fact]
    public void Two_policies_registered_with_one_name_are_refused()
    {
        // The second must not quietly win, nor the first: either would rerun operations on what their author did not ask.
        using var provider = Build(static services =>
        {
            services.AddSingleton(new RetryPolicyRegistration("transient-db", static p => p.On<IOException>()));
            services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
                static b => b.AddRetryPolicy("transient-db", static p => p.On<TimeoutException>()));
        });

        var act = () => Registry(provider);

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"transient-db\"*registered more than once*");
    }

    [Fact]
    public void ConfigureRetryPolicy_changes_a_registered_policys_times_whichever_is_called_first()
    {
        // An app may configure a satellite package's policy before or after the package registers it.
        using var provider = Build(static services =>
        {
            services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
                static b => b.ConfigureRetryPolicy("transient-db", static p => p.Times(4)));
            services.AddSingleton(new RetryPolicyRegistration("transient-db", static p => p.On<IOException>().Times(2)));
        });

        Registry(provider).TryGet("transient-db", out var policy).Should().BeTrue();
        policy!.Times.Should().Be(4);
    }

    [Fact]
    public void ConfigureRetryPolicy_changes_a_built_in_policys_times()
    {
        using var provider = Build(static services => services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
            static b => b.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, static p => p.Times(3))));

        Registry(provider).TryGet(RetryOnAttribute.DbConcurrencyConflict, out var policy).Should().BeTrue();
        policy!.Times.Should().Be(3);
    }

    [Fact]
    public void ConfigureRetryPolicy_of_a_policy_no_one_registered_is_refused()
    {
        // A typo here would otherwise leave the policy as it was, without a word.
        using var provider = Build(static services => services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
            static b => b.ConfigureRetryPolicy("transient-bd", static p => p.Times(3))));

        var act = () => Registry(provider);

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"transient-bd\"*not registered*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void A_policy_is_refused_times_outside_one_to_five(int times)
    {
        var builder = Builder();

        var add = () => builder.AddRetryPolicy("flaky", p => p.On<IOException>().Times(times));
        var configure = () => builder.ConfigureRetryPolicy(RetryOnAttribute.DbConcurrencyConflict, p => p.Times(times));

        add.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("times");
        configure.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("times");
    }

    [Fact]
    public void A_policy_that_matches_nothing_is_refused()
    {
        var add = () => Builder().AddRetryPolicy("flaky", static p => p.Times(2));

        add.Should().Throw<InvalidOperationException>().WithMessage("*\"flaky\"*On<TException>*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_policy_without_a_name_is_refused(string name)
    {
        // [RetryOn] cannot name it (BPP008).
        var add = () => Builder().AddRetryPolicy(name, static p => p.On<IOException>());
        var configure = () => Builder().ConfigureRetryPolicy(name, static p => p.Times(2));

        add.Should().Throw<ArgumentException>().WithParameterName("name");
        configure.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void A_registered_policy_is_not_changed_by_its_builder_afterwards()
    {
        RetryPolicyBuilder? kept = null;
        using var provider = Build(services => services.AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(
            b => b.AddRetryPolicy("flaky", p => kept = p.On<IOException>().Times(1))));

        kept!.On<TimeoutException>().Times(5);

        Registry(provider).TryGet("flaky", out var policy).Should().BeTrue();
        policy!.Times.Should().Be(1);
        policy.Matches(new TimeoutException()).Should().BeFalse();
        policy.Matches(new IOException()).Should().BeTrue();
    }

    private static BlueprintServiceBuilder Builder()
    {
        BlueprintServiceBuilder? builder = null;
        new ServiceCollection().AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>(b => builder = b);

        return builder!;
    }

    private static ServiceProvider Build(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection().AddLogging();
        configure(services);

        return services.BuildServiceProvider();
    }

    private static IRetryPolicyRegistry Registry(ServiceProvider provider)
    {
        return provider.GetRequiredService<IRetryPolicyRegistry>();
    }
}
