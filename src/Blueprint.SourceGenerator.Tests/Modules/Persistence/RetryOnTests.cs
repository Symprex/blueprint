using System.Text;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;
using FluentAssertions;

namespace Blueprint.SourceGenerator.Tests.Modules.Persistence;

/// <summary>
/// Issue #200: <c>[RetryOn("db-concurrency-conflict")]</c> reruns an operation whose unit of work save is refused, in a fresh scope. The
/// pipeline body becomes one attempt, run by a wrapper that reruns it; misuse is BPP003, BPP004 and BPP005.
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
            using Blueprint.Retry;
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
    public void When_operation_retries_on_a_refused_save_without_times_then_it_reruns_once()
    {
        var result = Generate(Command(attributes: "[RetryOn(\"db-concurrency-conflict\")]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("ExecuteRetryingAsync(this, context, 1, ");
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
            using Blueprint.Retry;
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
    [InlineData("\"transient-db\"", "transient-db")]
    [InlineData("\"Db-Concurrency-Conflict\"", "Db-Concurrency-Conflict")]
    [InlineData("null", "null")]
    public void When_operation_retries_on_an_unknown_policy_then_BPP008(string policyArgument, string reported)
    {
        // Only db-concurrency-conflict is known until named policies are registered; a typo must not compile to no retry at all.
        var result = Generate(Command(attributes: $"[RetryOn({policyArgument})]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP008")
            .Which.GetMessage().Should().Contain(reported).And.Contain("EnsureReferenceCommand");
    }

    private static string Command(string attributes, string members = "")
    {
        return $$"""
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Persistence;
            using Blueprint.Retry;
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
