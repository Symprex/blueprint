using System.Text;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;
using FluentAssertions;

namespace Blueprint.SourceGenerator.Tests.Modules.Persistence;

/// <summary>
/// Issue #203: an operation with an <c>[IdempotencyKey]</c> property looks the key up before its unit of work begins,
/// replaying a stored result with its links made again, and records its successful result before the save (ADR 0002). An
/// operation without one generates exactly what it did before.
/// </summary>
public class IdempotencyKeyTests
{
    [Fact]
    public async Task When_operation_declares_an_idempotency_key_then_its_pipeline_replays_before_the_unit_of_work_and_records_before_the_save()
    {
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())"));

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
    public void The_descriptor_of_an_operation_with_an_idempotency_key_stays_incrementally_cached()
    {
        // Compile<T> emits the output, then runs the generator again and asserts every step was cached. An emit error
        // would come back as a diagnostic, without the second run, so no diagnostics also says the cache was checked. The
        // pipeline generator's output reads the compilation, so it is made again on every run, with a key or without.
        var source = Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())");

        TestHelpers.Compile<OperationDescriptorSourceGenerator>(source).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void When_operation_declares_an_idempotency_key_then_its_descriptor_requires_one()
    {
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())"));

        result.Diagnostics.Should().BeEmpty();
        DescriptorSource(result).Should().Contain("this.IdempotencyKeyRequired = true;");
    }

    [Fact]
    public void When_operation_declares_no_idempotency_key_then_neither_its_pipeline_nor_its_descriptor_uses_one()
    {
        // The same property, bound from the same header, without [IdempotencyKey]: an ordinary header-bound property.
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())", keyAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().NotContain("idempotentRequest").And.NotContain("IdempotentReplay").And.NotContain("IdempotencyRecord");
        DescriptorSource(result).Should().NotContain("IdempotencyKeyRequired");
    }

    [Theory]
    [InlineData("WidgetApiResource", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.AcceptedResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.OkResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Model.Results<Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>, Blueprint.Runtime.Exec.NotFoundResult<WidgetApiResource>>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.StatusCodeResult", "object")]
    [InlineData("Blueprint.Runtime.Exec.OkResult", "object")]
    public void A_replay_reads_the_stored_content_back_as_the_declared_results_content(string resultType, string contentType)
    {
        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain($"FindIdempotentReplayAsync<{contentType}>(context, idempotentRequest, this.Logger)");
    }

    [Fact]
    public void A_replay_of_an_operation_with_no_result_reads_no_content()
    {
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;
            using Blueprint.Persistence;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [RootLink("/widgets/archive")]
                [HttpPost]
                [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
                public partial class ArchiveWidgetsCommand : ICommand
                {
                    [IdempotencyKey]
                    [FromHeader("Idempotency-Key")]
                    public string IdempotencyKey { get; set; } = "";

                    public static Task HandleAsync(ArchiveWidgetsCommand operation) => Task.CompletedTask;
                }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result, "ArchiveWidgetsCommand").Should().Contain("FindIdempotentReplayAsync<object>(context, idempotentRequest, this.Logger)");
    }

    [Fact]
    public void A_replay_of_an_operation_not_exposed_over_http_makes_no_links()
    {
        // Its pipeline has no link step, so its first answer had none to make again.
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Persistence;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
                public partial class ImportWidgetCommand : ICommand
                {
                    [IdempotencyKey]
                    public string IdempotencyKey { get; set; } = "";

                    public static Task HandleAsync(ImportWidgetCommand operation) => Task.CompletedTask;
                }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().BeEmpty();
        var pipeline = PipelineSource(result, "ImportWidgetCommand");
        pipeline.Should().Contain("FindIdempotentReplayAsync<object>(context, idempotentRequest, this.Logger)");
        pipeline.Should().NotContain("PopulateHateoasLinksAsync");
    }

    [Fact]
    public void A_key_declared_on_a_base_operation_opts_the_operation_in()
    {
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;
            using Blueprint.Persistence;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                public abstract class IdempotentCommandBase
                {
                    [IdempotencyKey]
                    [FromHeader("Idempotency-Key")]
                    public string RequestKey { get; set; } = "";
                }

                [RootLink("/widgets/archive")]
                [HttpPost]
                [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
                public partial class ArchiveWidgetsCommand : IdempotentCommandBase, ICommand
                {
                    public static Task HandleAsync(ArchiveWidgetsCommand operation) => Task.CompletedTask;
                }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result, "ArchiveWidgetsCommand").Should().Contain("CreateIdempotentRequest(context, operation.RequestKey, \"RequestKey\")");
    }

    private static string Command(string resultType, string body, string keyAttribute = "[IdempotencyKey]")
    {
        return $$"""
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;
            using Blueprint.Persistence;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                public partial class WidgetApiResource : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                [RootLink("/widgets")]
                [HttpPost]
                [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
                public partial class CreateWidgetCommand : ICommand<{{resultType}}>
                {
                    {{keyAttribute}}
                    [FromHeader("Idempotency-Key")]
                    public string IdempotencyKey { get; set; } = "";

                    public string Name { get; set; } = "";

                    public static Task<{{resultType}}> HandleAsync(CreateWidgetCommand operation) => {{body}};
                }
            }
            """;
    }

    private static string PipelineSource(MultiGeneratorGenerationResult result, string operationName = "CreateWidgetCommand")
    {
        return result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator))
            .Single(s => s.HintName.EndsWith(operationName + "ExecutorPipeline.g.cs", StringComparison.Ordinal))
            .SourceText;
    }

    private static string DescriptorSource(MultiGeneratorGenerationResult result)
    {
        return result.GetGeneratedSources(nameof(OperationDescriptorSourceGenerator))
            .Single(static s => s.HintName.Contains("CreateWidgetCommand", StringComparison.Ordinal))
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
