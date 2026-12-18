using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;

namespace Blueprint.SourceGenerator.Tests.Modules.Persistence;

/// <summary>
/// Issue #242: a command that declares no <c>[IdempotencyKey]</c> property, but could, is marked eligible for the app-wide
/// key <c>UseIdempotencyKeys()</c> turns on, and its pipeline carries the replay and record steps, dormant unless its app
/// opted in, with the concurrency rerun only for a request that sent a key (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide keys). A command that could
/// not take a key is skipped, not refused.
/// </summary>
public class AppWideIdempotencyKeyTests
{
    // The test compilation references the assemblies this process has loaded; IFormFile's must be one of them.
    private static readonly Type _formFileType = typeof(Microsoft.AspNetCore.Http.IFormFile);

    [Fact]
    public async Task An_eligible_commands_pipeline_reads_the_request_key_when_its_app_opted_in_and_reruns_only_with_a_key()
    {
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())"));

        result.Diagnostics.Should().BeEmpty();

        await Verify(PipelineSource(result))
            .UseDirectory("Snapshots");
    }

    [Fact]
    public void An_eligible_commands_descriptor_says_it_is_eligible()
    {
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())"));

        result.Diagnostics.Should().BeEmpty();
        DescriptorSource(result).Should().Contain("this.AppWideIdempotencyKeyEligible = true;");
        DescriptorSource(result).Should().NotContain("this.IdempotencyStoreRequired = true;", "only an app that opts in needs a store");
    }

    [Fact]
    public void An_eligible_command_that_names_the_concurrency_rerun_itself_keeps_it_for_every_request()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            operationAttributes: "[RetryOn(RetryOnAttribute.DbConcurrencyConflict, Times = 2)]"));

        result.Diagnostics.Should().BeEmpty();
        var pipeline = PipelineSource(result);
        pipeline.Should().Contain("[new(\"db-concurrency-conflict\", 2)]");
        pipeline.Should().NotContain("_appWideIdempotencyKeyRetryPolicies", "the rerun it names already answers a concurrent duplicate");
        pipeline.Should().Contain("CreateAppWideIdempotentRequest(context)");
    }

    [Fact]
    public void An_eligible_commands_other_retry_policies_are_kept_with_the_rerun_a_key_brings()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            operationAttributes: "[RetryOn(\"transient-db\")]"));

        result.Diagnostics.Should().BeEmpty();
        var pipeline = PipelineSource(result);
        pipeline.Should().Contain("_retryPolicyUses =\r\n            [new(\"transient-db\", 0)];".ReplaceLineEndings());
        pipeline.Should().Contain("_appWideIdempotencyKeyRetryPolicyUses =\r\n            [new(\"transient-db\", 0), new(\"db-concurrency-conflict\", 0)];".ReplaceLineEndings());
    }

    [Fact]
    public void An_eligible_command_returning_a_resource_event_with_its_data_records_it_before_the_save()
    {
        var result = Generate(Command(
            resultType: "Blueprint.Runtime.Exec.ResourceEventResult<WidgetApiResource>",
            body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().BeEmpty();
        var pipeline = PipelineSource(result);
        var record = pipeline.IndexOf("AddIdempotencyRecord(", StringComparison.Ordinal);

        record.Should().BePositive();
        pipeline.IndexOf("SaveUnitOfWorkAsync(", StringComparison.Ordinal).Should().BeGreaterThan(record);
    }

    [Theory]
    [InlineData("[DoNotSaveChanges]", "WidgetApiResource", "", "ICommand")]
    [InlineData("[Blueprint.Rebus.NoRebusTransaction]", "WidgetApiResource", "", "ICommand")]
    [InlineData("[AllowAnonymous]", "WidgetApiResource", "", "ICommand")]
    [InlineData("", "Blueprint.Runtime.Exec.PlainTextResult", "", "ICommand")]
    [InlineData("", "Blueprint.Http.ResourceEvent", "", "ICommand")]
    [InlineData("", "Blueprint.Runtime.Exec.ResourceEventResult", "", "ICommand")]
    [InlineData("", "Blueprint.Http.ResourceCreated<WidgetApiResource>", "", "ICommand")]
    [InlineData("", "Blueprint.Http.ResourceDeleted<WidgetApiResource>", "", "ICommand")]
    [InlineData("", "WidgetApiResource", "public System.IO.Stream? Content { get; set; }", "ICommand")]
    [InlineData("", "WidgetApiResource", "[IdempotencyKey] public IdempotencyKey? IdempotencyKey { get; set; }", "ICommand")]
    [InlineData("", "WidgetApiResource", "[IdempotencyKey(Forwarded = true)] public IdempotencyKey? IdempotencyKey { get; set; }", "ICommand")]
    [InlineData("", "WidgetApiResource", "public Microsoft.AspNetCore.Http.IFormFile? File { get; set; }", "ICommand")]
    [InlineData("", "Blueprint.Runtime.Http.RedirectResult", "", "ICommand")]
    [InlineData("", "Blueprint.Http.HttpResult", "", "ICommand")]
    [InlineData("", "WidgetApiResource", "", "IQuery")]
    public void A_command_that_could_not_take_a_key_builds_as_before_with_no_app_wide_key(string operationAttributes, string resultType, string members, string kind)
    {
        var result = Generate(Command(
            resultType: resultType,
            body: "throw new System.NotImplementedException()",
            operationAttributes: operationAttributes,
            members: members,
            kind: kind,
            nameProperty: members.Contains("Stream", StringComparison.Ordinal) ? string.Empty : "public string Name { get; set; } = \"\";"));

        result.Diagnostics.Should().BeEmpty("an ineligible command is skipped, not refused");
        DescriptorSource(result).Should().NotContain("AppWideIdempotencyKeyEligible");
        PipelineSource(result).Should().NotContain("CreateAppWideIdempotentRequest").And.NotContain("_appWideIdempotencyKeyRetryPolicies");
    }

    [Fact]
    public void A_command_with_no_declared_result_builds_as_before_with_no_app_wide_key()
    {
        // A non-generic ICommand's result is known only at run time, so it could be one no record holds (here plain text),
        // which used to leave the command validating keys and rerunning but answering every repeat by running again.
        var result = Generate(Command(
            resultType: "Blueprint.Runtime.Exec.PlainTextResult",
            body: "throw new System.NotImplementedException()").Replace(
                "CreateWidgetCommand : ICommand<Blueprint.Runtime.Exec.PlainTextResult>",
                "CreateWidgetCommand : ICommand",
                StringComparison.Ordinal));

        result.Diagnostics.Should().BeEmpty("an ineligible command is skipped, not refused");
        DescriptorSource(result).Should().NotContain("AppWideIdempotencyKeyEligible");
        PipelineSource(result).Should().NotContain("CreateAppWideIdempotentRequest").And.NotContain("_appWideIdempotencyKeyRetryPolicies");
    }

    private static string Command(string resultType, string body, string operationAttributes = "", string members = "", string kind = "ICommand", string nameProperty = "public string Name { get; set; } = \"\";")
    {
        return $$"""
            #nullable enable
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;
            using Blueprint.Idempotency;
            using Blueprint.Persistence;
            using Blueprint.Retry;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                public partial class WidgetApiResource : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                [RootLink("/widgets/{Id}")]
                public partial class GetWidgetQuery : IQuery<WidgetApiResource>
                {
                    public string Id { get; set; } = "";

                    public static Task<WidgetApiResource> HandleAsync(GetWidgetQuery operation) => Task.FromResult(new WidgetApiResource { Id = operation.Id });
                }

                [RootLink("/widgets")]
                [HttpPost]
                {{operationAttributes}}
                public partial class CreateWidgetCommand : {{kind}}<{{resultType}}>
                {
                    {{nameProperty}}

                    {{members}}

                    public static Task<{{resultType}}> HandleAsync(CreateWidgetCommand operation) => {{body}};
                }
            }

            namespace Blueprint.Rebus
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class NoRebusTransactionAttribute : System.Attribute { }
            }
            """;
    }

    private static string PipelineSource(MultiGeneratorGenerationResult result)
    {
        return result.GetGeneratedSources(nameof(OperationExecutorPipelineSourceGenerator))
            .Single(static s => s.HintName.EndsWith("CreateWidgetCommandExecutorPipeline.g.cs", StringComparison.Ordinal))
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
