using System.Text;
using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;
using Blueprint.SourceGenerator.Modules;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Blueprint.SourceGenerator.Tests.Modules.Auditing;

/// <summary>
/// Tests that <see cref="AuditingModule"/> correctly generates audit-sink invocation code
/// in PostExecution and respects the <c>[DoNotAudit]</c> opt-out attribute.
/// </summary>
public class AuditingModuleTests
{
    // ── Pipeline plan tests ───────────────────────────────────────────

    [Fact]
    public void When_normal_operation_then_pipeline_has_post_execution_audit_contribution()
    {
        var compilation = CreateCompilation(
            """
            using Blueprint.Model;
            using System.Threading.Tasks;

            namespace TestNamespace;

            public partial class GetOrderQuery : IQuery<string>
            {
                public static Task<string> HandleAsync(GetOrderQuery operation)
                {
                    return Task.FromResult("ok");
                }
            }
            """);

        var config = new BlueprintSourceGenerationConfig(
        [
            new HandlerExecutionModule(),
            new AuditingModule(),
            new PipelineReturnModule(),
        ]);
        var result = config.BuildPipelinePlan("TestNamespace.GetOrderQuery", compilation);

        result.Diagnostics.Should().BeEmpty();
        result.Value.Should().NotBeNull();
        result.Value!.Contributions.Should().Contain(
            new PipelineContribution(PipelineStage.PostExecution, nameof(AuditingModule)));
    }

    [Fact]
    public void When_operation_has_DoNotAudit_then_pipeline_still_contributes_its_commit_mark()
    {
        var compilation = CreateCompilation(
            """
            using Blueprint.Auditing;
            using Blueprint.Model;
            using System.Threading.Tasks;

            namespace TestNamespace;

            [DoNotAudit]
            public partial class HealthCheckQuery : IQuery<string>
            {
                public static Task<string> HandleAsync(HealthCheckQuery operation)
                {
                    return Task.FromResult("healthy");
                }
            }
            """);

        var config = new BlueprintSourceGenerationConfig(
        [
            new HandlerExecutionModule(),
            new AuditingModule(),
            new PipelineReturnModule(),
        ]);
        var result = config.BuildPipelinePlan("TestNamespace.HealthCheckQuery", compilation);

        result.Diagnostics.Should().BeEmpty();
        result.Value.Should().NotBeNull();

        // It is not audited, but its commit is still marked, for any other completion observer to be told of.
        result.Value!.Contributions.Should().Contain(
            static c => c.ContributorId == nameof(AuditingModule));
    }

    [Fact]
    public void When_command_operation_then_pipeline_has_audit_contribution()
    {
        var compilation = CreateCompilation(
            """
            using Blueprint.Model;
            using System.Threading.Tasks;

            namespace TestNamespace;

            public partial class CreateOrderCommand : ICommand<string>
            {
                public static Task<string> HandleAsync(CreateOrderCommand operation)
                {
                    return Task.FromResult("created");
                }
            }
            """);

        var config = new BlueprintSourceGenerationConfig(
        [
            new HandlerExecutionModule(),
            new AuditingModule(),
            new PipelineReturnModule(),
        ]);
        var result = config.BuildPipelinePlan("TestNamespace.CreateOrderCommand", compilation);

        result.Diagnostics.Should().BeEmpty();
        result.Value.Should().NotBeNull();
        result.Value!.Contributions.Should().Contain(
            new PipelineContribution(PipelineStage.PostExecution, nameof(AuditingModule)));
    }

    // ── Pipeline snapshot test ────────────────────────────────────────

    [Fact]
    public async Task When_operation_with_handler_then_pipeline_snapshot_has_no_audit_sink_call()
    {
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                public partial class GetOrderQuery : IQuery<string>
                {
                    public string OrderId { get; set; }

                    public static Task<string> HandleAsync(GetOrderQuery operation)
                    {
                        return Task.FromResult("result");
                    }
                }
            }
            """;

        var generators = new[]
        {
            TestHelpers.CreateTrackedGenerator<OperationDescriptorSourceGenerator>(),
            TestHelpers.CreateTrackedGenerator<OperationExecutorPipelineSourceGenerator>(),
        };

        var result = TestHelpers.CompileWithTrackedGenerators(
            generators,
            [source],
            ["Input0.cs"]);

        result.Diagnostics.Should().BeEmpty("the compilation should have no diagnostics");

        var pipelineSources = result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator));
        pipelineSources.Should().HaveCountGreaterThanOrEqualTo(1, "pipeline should be generated");

        var outputText = new StringBuilder();
        foreach (var s in pipelineSources.OrderBy(static s => s.HintName))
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
    public void When_DoNotAudit_operation_then_pipeline_snapshot_excludes_audit_code()
    {
        const string source = """
            using Blueprint;
            using Blueprint.Auditing;
            using Blueprint.Model;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [DoNotAudit]
                public partial class HealthCheckQuery : IQuery<string>
                {
                    public static Task<string> HandleAsync(HealthCheckQuery operation)
                    {
                        return Task.FromResult("healthy");
                    }
                }
            }
            """;

        var generators = new[]
        {
            TestHelpers.CreateTrackedGenerator<OperationDescriptorSourceGenerator>(),
            TestHelpers.CreateTrackedGenerator<OperationExecutorPipelineSourceGenerator>(),
        };

        var result = TestHelpers.CompileWithTrackedGenerators(
            generators,
            [source],
            ["Input0.cs"]);

        result.Diagnostics.Should().BeEmpty("the compilation should have no diagnostics");

        var pipelineSources = result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator));
        pipelineSources.Should().HaveCountGreaterThanOrEqualTo(1, "pipeline should be generated");

        var outputText = new StringBuilder();
        foreach (var s in pipelineSources.OrderBy(static s => s.HintName))
        {
            outputText.AppendLine(s.HintName + ":");
            outputText.AppendLine();
            outputText.AppendLine(s.SourceText);
            outputText.AppendLine();
        }

        // The pipeline should NOT contain any audit sink code
        var fullOutput = outputText.ToString();
        fullOutput.Should().NotContain("auditSink", "DoNotAudit should exclude audit code from the pipeline");
        fullOutput.Should().NotContain("IAuditSink");
        fullOutput.Should().Contain("MarkCommitted(context, handlerResult);", "its commit is marked whether or not it is audited");
    }

    [Fact]
    public void When_operation_is_auditable_then_pipeline_does_not_call_the_audit_sink()
    {
        // The sink is called by the completion observer AddBlueprintApi registers (#241), not by the pipeline
        const string source = """
            using Blueprint;
            using Blueprint.Model;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                public partial class GetOrderQuery : IQuery<string>
                {
                    public static Task<string> HandleAsync(GetOrderQuery operation)
                    {
                        return Task.FromResult("result");
                    }
                }
            }
            """;

        var generators = new[]
        {
            TestHelpers.CreateTrackedGenerator<OperationDescriptorSourceGenerator>(),
            TestHelpers.CreateTrackedGenerator<OperationExecutorPipelineSourceGenerator>(),
        };

        var result = TestHelpers.CompileWithTrackedGenerators(generators, [source], ["Input0.cs"]);

        result.Diagnostics.Should().BeEmpty("the compilation should have no diagnostics");

        var fullOutput = string.Concat(result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator)).Select(static s => s.SourceText));
        fullOutput.Should().NotContain("AuditSink", "the audit sink is called by a completion observer, not by the generated pipeline");
        fullOutput.Should().Contain("MarkCommitted(context, handlerResult);", "the observer audits the result its commit was marked with");
        fullOutput.Should().NotContain("WriteDeferredNestedAudits", "the pipeline writes no audit record of its own, so it has none deferred to write");
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static CSharpCompilation CreateCompilation(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrWhiteSpace(assembly.Location))
            .Select(static assembly => (MetadataReference)MetadataReference.CreateFromFile(assembly.Location))
            .ToList();

        references.Add(MetadataReference.CreateFromFile(typeof(Blueprint.Model.IOperation).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(Blueprint.Auditing.DoNotAuditAttribute).Assembly.Location));

        return CSharpCompilation.Create(
            assemblyName: "AuditingModuleTests",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
