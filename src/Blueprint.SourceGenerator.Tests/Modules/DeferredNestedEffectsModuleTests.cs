using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;

namespace Blueprint.SourceGenerator.Tests.Modules;

/// <summary>
/// Proves the <c>DeferredNestedEffectsModule</c> renders the last PostExecution step, after resource expansion, which
/// commits, writes and flushes what operations executed nested left the root after its own steps had run (#204).
/// </summary>
public class DeferredNestedEffectsModuleTests
{
    [Fact]
    public void When_operation_expands_its_result_then_what_nested_executions_left_is_completed_after_the_expansion()
    {
        var lines = GeneratePipelineLines(
            """
            public class Department : ApiResource
            {
                public override string Object => "department";
            }

            public class Employee : ApiResource
            {
                public override string Object => "employee";

                [Blueprint.Model.Attributes.AlwaysExpand]
                public Expandable<Department> Department { get; set; } = new("dept-1");
            }

            public partial class GetEmployeeQuery : IQuery<Employee>
            {
                public static Task<Employee> HandleAsync(GetEmployeeQuery operation) => Task.FromResult(new Employee());
            }
            """);

        var expansionLine = lines.FindIndex(static l => l.Contains("ResourceExpansionRuntime", StringComparison.Ordinal));
        var completionLine = lines.FindIndex(static l => l == "await CompleteDeferredNestedEffectsAsync(context, handlerResult).ConfigureAwait(false);");

        expansionLine.Should().BeGreaterThanOrEqualTo(0, "the result is expanded");
        completionLine.Should().BeGreaterThan(expansionLine, "an expander's nested execution comes after the root's own steps");
    }

    [Fact]
    public void When_command_publishes_no_messages_then_its_last_step_commits_no_outbox()
    {
        // Its handler commits the outbox itself, nested messages included.
        var lines = GeneratePipelineLines(
            """
            [Blueprint.Messaging.DoNotPublishMessages]
            public partial class QuietCommand : ICommand
            {
                public static Task HandleAsync(QuietCommand operation) => Task.CompletedTask;
            }
            """);

        lines.Should().Contain("await CompleteDeferredNestedEffectsAsync(context, handlerResult, commitMessageOutbox: false).ConfigureAwait(false);");
    }

    private static List<string> GeneratePipelineLines(string operationSource)
    {
        var source = $$"""
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Runtime.Exec;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                {{operationSource}}
            }
            """;

        var generators = new[]
        {
            TestHelpers.CreateTrackedGenerator<OperationDescriptorSourceGenerator>(),
            TestHelpers.CreateTrackedGenerator<OperationExecutorPipelineSourceGenerator>(),
        };

        var result = TestHelpers.CompileWithTrackedGenerators(generators, [source], ["Input0.cs"]);

        result.Diagnostics.Should().BeEmpty();

        return result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator))
            .SelectMany(static s => s.SourceText.ToString().Split('\n'))
            .Select(static l => l.Trim())
            .ToList();
    }
}
