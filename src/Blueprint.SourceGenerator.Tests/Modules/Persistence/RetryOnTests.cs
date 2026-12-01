using System.Text;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;
using FluentAssertions;

namespace Blueprint.SourceGenerator.Tests.Modules.Persistence;

/// <summary>
/// Issue #200: <c>[RetryOn("db-concurrency-conflict")]</c> reruns an operation whose unit of work save is refused, in a fresh scope. The
/// pipeline body becomes one attempt, run by a wrapper that reruns it; misuse is BPP003 to BPP008. Issue #205: the policy
/// name is open, so any name but an empty one compiles, and only <c>db-concurrency-conflict</c> needs a save.
/// </summary>
public class RetryOnTests
{
    [Fact]
    public async Task When_operation_retries_on_a_refused_save_then_its_pipeline_body_is_an_attempt_the_wrapper_reruns()
    {
        const string source = """
            using System.Net;
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Persistence;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [RetryOn("db-concurrency-conflict", Times = 2)]
                [ConcurrencyConflictError(nameof(ConcurrentUpdate))]
                public partial class EnsureReferenceCommand : ICommand
                {
                    public static readonly ApiExceptionFactory ConcurrentUpdate = new("Reference changed concurrently", "reference_concurrent_update", HttpStatusCode.Conflict);

                    public static Task HandleAsync(EnsureReferenceCommand operation) => Task.CompletedTask;
                }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().BeEmpty();

        var outputText = new StringBuilder();
        foreach (var s in result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator)).OrderBy(static s => s.HintName))
        {
            outputText.AppendLine(s.HintName + ":");
            outputText.AppendLine();
            outputText.AppendLine(s.SourceText);
            outputText.AppendLine();
        }

        await Verify(outputText)
            .UseDirectory("Snapshots");
    }

    [Fact]
    public void When_operation_does_not_retry_on_a_refused_save_then_its_pipeline_has_no_attempt_method()
    {
        var result = Generate(Command(attributes: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().NotContain("ExecuteAttemptAsync").And.NotContain("ExecuteRetryingAsync");
    }

    [Fact]
    public void When_operation_retries_without_times_then_its_pipeline_asks_for_the_policys_own_times()
    {
        // Zero is "the policy's own Times", which the runtime reads from the registered policy: an app can change it.
        var result = Generate(Command(attributes: "[RetryOn(\"db-concurrency-conflict\")]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("[new(\"db-concurrency-conflict\", 0)]")
            .And.Contain("ExecuteRetryingAsync(this, context, this._retryPolicies, ");
    }

    [Theory]
    [InlineData("transient-db")]
    [InlineData("Db-Concurrency-Conflict")]
    public void When_operation_retries_on_any_other_policy_name_then_its_pipeline_names_it(string policy)
    {
        // Names are open: whether one is registered is known only to the running app, which fails as the pipeline is made.
        var result = Generate(Command(attributes: $"[RetryOn(\"{policy}\")]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain($"[new(\"{policy}\", 0)]")
            .And.Contain("ExecuteRetryingAsync(this, context, this._retryPolicies, ");
    }

    [Fact]
    public void When_operation_names_its_times_for_an_app_policy_then_its_pipeline_asks_for_them()
    {
        var result = Generate(Command(attributes: "[RetryOn(\"flaky-upstream\", Times = 3)]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("[new(\"flaky-upstream\", 3)]");
    }

    [Fact]
    public void When_operation_that_does_not_save_retries_on_another_policy_then_it_is_still_rerun()
    {
        // Only db-concurrency-conflict needs the pipeline's save (BPP003). Another policy reruns on what the handler throws,
        // so leaving out its wrapper here would compile to an operation that is never rerun.
        var result = Generate(Command(attributes: "[RetryOn(\"transient-db\")][DoNotSaveChanges]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("[new(\"transient-db\", 0)]")
            .And.Contain("ExecuteRetryingAsync(this, context, this._retryPolicies, ")
            .And.NotContain("SaveUnitOfWorkAsync");
    }

    [Fact]
    public void When_operation_that_does_not_save_retries_on_a_refused_save_then_BPP003()
    {
        var result = Generate(Command(attributes: "[RetryOn(\"db-concurrency-conflict\")][DoNotSaveChanges]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP003")
            .Which.GetMessage().Should().Contain("EnsureReferenceCommand");
    }

    [Fact]
    public void When_operation_with_no_rebus_transaction_retries_on_a_refused_save_then_BPP004()
    {
        // Without the pipeline's own Rebus transaction, a send joins the host's and survives the refused attempt (ADR 0001).
        var source = Command(attributes: "[RetryOn(\"db-concurrency-conflict\")][Blueprint.Rebus.NoRebusTransaction]") + """

            namespace Blueprint.Rebus
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class NoRebusTransactionAttribute : System.Attribute { }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP004")
            .Which.GetMessage().Should().Contain("EnsureReferenceCommand");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(6)]
    public void When_operation_retries_on_a_refused_save_times_outside_one_to_five_then_BPP005(int retries)
    {
        var result = Generate(Command(attributes: $"[RetryOn(\"db-concurrency-conflict\", Times = {retries})]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP005")
            .Which.GetMessage().Should().Contain(retries.ToString(System.Globalization.CultureInfo.InvariantCulture)).And.Contain("EnsureReferenceCommand");
    }

    [Theory]
    [InlineData("System.IO.Stream")]
    [InlineData("System.IO.MemoryStream")]
    public void When_operation_with_a_stream_retries_on_a_refused_save_then_BPP006(string streamType)
    {
        // The stream is read once, by the first attempt; a rerun would be handed it at its end and see an empty body. A
        // stream of a derived type, which an in-process caller can hand over, is read once just the same.
        var result = Generate(Command(attributes: "[RetryOn(\"db-concurrency-conflict\")]", members: $"public {streamType}? Content {{ get; set; }}"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP006")
            .Which.GetMessage().Should().Contain("EnsureReferenceCommand").And.Contain("Content");
    }

    [Fact]
    public void When_a_background_task_retries_on_a_refused_save_then_BPP007()
    {
        // The task executor restores the captured tenant and user into the task's own scope, which an attempt's scope of
        // its own would not have; the task runner retries a failed task with its context restored instead.
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Persistence;
            using Blueprint.Tasks;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [RetryOn("db-concurrency-conflict")]
                public partial class EnsureReferenceTask : IBackgroundTask
                {
                    public static Task InvokeAsync() => Task.CompletedTask;
                }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP007")
            .Which.GetMessage().Should().Contain("EnsureReferenceTask");
    }

    [Theory]
    [InlineData("null", "null")]
    [InlineData("\"\"", "\"\"")]
    [InlineData("\"   \"", "\"   \"")]
    public void When_operation_retries_on_no_policy_name_then_BPP008(string policyArgument, string reported)
    {
        // No registry can hold a policy without a name, so this can never be rerun.
        var result = Generate(Command(attributes: $"[RetryOn({policyArgument})]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP008")
            .Which.GetMessage().Should().Contain($"[RetryOn({reported})]").And.Contain("EnsureReferenceCommand");
    }

    [Fact]
    public void When_operation_with_no_rebus_transaction_retries_on_another_policy_then_BPP004_names_it()
    {
        // What makes a rerun safe is the same whichever policy reruns it.
        var source = Command(attributes: "[RetryOn(\"transient-db\")][Blueprint.Rebus.NoRebusTransaction]") + """

            namespace Blueprint.Rebus
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class NoRebusTransactionAttribute : System.Attribute { }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP004")
            .Which.GetMessage().Should().Contain("[RetryOn(\"transient-db\")]").And.Contain("EnsureReferenceCommand");
    }

    [Fact]
    public void When_operation_with_a_stream_retries_on_another_policy_then_BPP006_names_it()
    {
        var result = Generate(Command(attributes: "[RetryOn(\"transient-db\")]", members: "public System.IO.Stream? Content { get; set; }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP006")
            .Which.GetMessage().Should().Contain("[RetryOn(\"transient-db\")]").And.Contain("EnsureReferenceCommand").And.Contain("Content");
    }

    [Fact]
    public void When_a_background_task_retries_on_another_policy_then_BPP007_names_it()
    {
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Persistence;
            using Blueprint.Tasks;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [RetryOn("transient-db")]
                public partial class EnsureReferenceTask : IBackgroundTask
                {
                    public static Task InvokeAsync() => Task.CompletedTask;
                }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP007")
            .Which.GetMessage().Should().Contain("[RetryOn(\"transient-db\")]").And.Contain("EnsureReferenceTask");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void When_operation_asks_another_policy_for_times_outside_one_to_five_then_BPP005_names_it(int times)
    {
        // Zero is what the attribute holds when Times is left out; written out, it asks for no reruns at all.
        var result = Generate(Command(attributes: $"[RetryOn(\"transient-db\", Times = {times})]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP005")
            .Which.GetMessage().Should().Contain($"[RetryOn(\"transient-db\", Times = {times})]").And.Contain("EnsureReferenceCommand");
    }

    private static string Command(string attributes, string members = "")
    {
        return $$"""
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Persistence;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                {{attributes}}
                public partial class EnsureReferenceCommand : ICommand
                {
                    {{members}}

                    public static Task HandleAsync(EnsureReferenceCommand operation) => Task.CompletedTask;
                }
            }
            """;
    }

    private static string PipelineSource(MultiGeneratorGenerationResult result)
    {
        return result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator))
            .Single(static s => s.HintName.EndsWith("EnsureReferenceCommandExecutorPipeline.g.cs", StringComparison.Ordinal))
            .SourceText;
    }

    private static MultiGeneratorGenerationResult Generate(string source)
    {
        var generators = new[]
        {
            TestHelpers.CreateTrackedGenerator<OperationDescriptorSourceGenerator>(),
            TestHelpers.CreateTrackedGenerator<OperationExecutorPipelineSourceGenerator>(),
        };

        return TestHelpers.CompileWithTrackedGenerators(generators, [source], ["Input0.cs"]);
    }
}
