using System.Text;
using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;

namespace Blueprint.SourceGenerator.Tests.Modules.Persistence;

/// <summary>
/// Issue #203: an operation with an <c>[IdempotencyKey]</c> property looks the key up before its unit of work begins,
/// replaying a stored result with its links made again, and records its successful result before the save (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md). An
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

    [Theory]
    [InlineData("Blueprint.Http.ResourceEvent<WidgetApiResource>")]
    [InlineData("Blueprint.Http.ResourceCreated<WidgetApiResource>")]
    [InlineData("Blueprint.Http.ResourceDeleted<WidgetApiResource>")]
    [InlineData("Blueprint.Model.Results<Blueprint.Http.ResourceUpdated<WidgetApiResource>, Blueprint.Runtime.Exec.NotFoundResult<WidgetApiResource>>")]
    public void When_the_declared_result_is_a_legacy_resource_event_then_BPP012(string resultType)
    {
        // The pipeline records no legacy ResourceEvent, so the key would be accepted and every repeat run again.
        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand")
            .And.Contain("never recorded")
            .And.Contain("ResourceEventResult<T>")
            .And.NotContainEquivalentOf("self query", "there is none to load the event's data with");
    }

    [Theory]
    [InlineData("Blueprint.Http.ResourceEvent<PaymentApiResource>")]
    [InlineData("Blueprint.Http.ResourceDeleted<PaymentApiResource>")]
    [InlineData("Blueprint.Http.ResourceEvent<EmployeeApiResource>")]
    [InlineData("Blueprint.Http.ResourceUpdated<EmployeeApiResource>")]
    [InlineData("Blueprint.Model.Results<Blueprint.Http.ResourceUpdated<WidgetApiResource>, Blueprint.Runtime.Exec.OkResult<OwnerApiResource>>")]
    public void When_a_legacy_resource_events_content_could_not_be_replayed_either_then_BPP012_says_the_event_is_never_recorded(string resultType)
    {
        // The content was once reported first (an abstract type, Expandable<T> properties, a union of more than one), and
        // the event was refused all the same once that had been put right.
        const string declarations = """
            public abstract partial class PaymentApiResource : ApiResource { }
            public partial class OwnerApiResource : ApiResource { }
            public partial class EmployeeApiResource : ApiResource { public Expandable<OwnerApiResource>? Owner { get; set; } }
            """;

        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()", declarations: declarations));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand").And.Contain("never recorded");
    }

    [Theory]
    [InlineData("Blueprint.Http.ResourceEvent<WidgetApiResource>")]
    [InlineData("Blueprint.Http.ResourceDeleted<WidgetApiResource>")]
    public void When_a_query_declares_a_legacy_resource_event_then_BPP012_as_for_a_command(string resultType)
    {
        // A query's event is never recorded either, so without the refusal its key would be accepted and every repeat run
        // again.
        var source = Command(resultType: resultType, body: "throw new System.NotImplementedException()")
            .Replace($"ICommand<{resultType}>", $"IQuery<{resultType}>", StringComparison.Ordinal);

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand").And.Contain("ResourceEventResult<T>");
    }

    [Fact]
    public void A_resource_event_result_is_recorded_before_the_save_as_any_other_result()
    {
        var result = Generate(Command(resultType: "Blueprint.Runtime.Exec.ResourceEventResult<WidgetApiResource>", body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().BeEmpty();
        var pipeline = PipelineSource(result);
        pipeline.IndexOf("AddIdempotencyRecord(", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(pipeline.IndexOf("SaveUnitOfWorkAsync(", StringComparison.Ordinal));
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
        DescriptorSource(result).Should().Contain("this.IdempotencyStoreRequired = true;");
    }

    [Fact]
    public void By_default_an_idempotency_key_is_optional_so_the_descriptor_does_not_force_it()
    {
        // An older client sends no key, and must keep working: only an explicit choice forces one (#213).
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())"));

        result.Diagnostics.Should().BeEmpty();
        DescriptorSource(result).Should().NotContain("IdempotencyKeyForced");
    }

    [Theory]
    [InlineData("[IdempotencyKey(Required = true)]", true)]
    [InlineData("[IdempotencyKey(Forwarded = true, Required = true)]", false)]
    public void A_required_idempotency_key_forces_the_descriptors_key(string keyAttribute, bool stored)
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: keyAttribute,
            retryAttribute: stored ? "[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]" : string.Empty));

        result.Diagnostics.Should().BeEmpty();
        DescriptorSource(result).Should().Contain("this.IdempotencyKeyForced = true;");
        DescriptorSource(result).Contains("this.IdempotencyStoreRequired = true;", StringComparison.Ordinal).Should().Be(stored);
    }

    [Fact]
    public void When_operation_declares_no_idempotency_key_then_it_stores_none_unless_its_app_opts_in()
    {
        // The same property, bound from the same header, without [IdempotencyKey]: an ordinary header-bound property. The
        // command is left the app-wide key (#242), which reads the request's key only when its app opted in, and needs no
        // store until then.
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())", keyAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().NotContain("CreateIdempotentRequest(").And.Contain("var idempotentRequest = CreateAppWideIdempotentRequest(context);");
        DescriptorSource(result).Should().NotContain("IdempotencyStoreRequired");
    }

    [Theory]
    [InlineData("WidgetApiResource", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.AcceptedResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.OkResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Model.Results<Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>, Blueprint.Runtime.Exec.NotFoundResult<WidgetApiResource>>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.StatusCodeResult", "object")]
    [InlineData("Blueprint.Runtime.Exec.OkResult", "object")]
    [InlineData("Blueprint.Runtime.Exec.ResourceEventResult<WidgetApiResource>", "global::TestNamespace.WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.KeyOnlyResourceEventResult", "object")]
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
            using Blueprint.Idempotency;
            using Blueprint.Persistence;
            using Blueprint.Retry;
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
                    public IdempotencyKey? IdempotencyKey { get; set; }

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
            using Blueprint.Idempotency;
            using Blueprint.Persistence;
            using Blueprint.Retry;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                [RetryOn(RetryOnAttribute.DbConcurrencyConflict)]
                public partial class ImportWidgetCommand : ICommand
                {
                    [IdempotencyKey]
                    public IdempotencyKey? IdempotencyKey { get; set; }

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
            using Blueprint.Idempotency;
            using Blueprint.Persistence;
            using Blueprint.Retry;
            using System.Threading.Tasks;

            namespace TestNamespace
            {
                [BlueprintAppScan]
                public partial class TestApp : BlueprintApp { }

                public abstract class IdempotentCommandBase
                {
                    [IdempotencyKey]
                    [FromHeader("Idempotency-Key")]
                    public IdempotencyKey? RequestKey { get; set; }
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

    [Fact]
    public void When_an_anonymous_operation_declares_an_idempotency_key_then_BPP010()
    {
        // An anonymous caller has no identity to scope the key to, so one caller could replay another's answer.
        var result = Generate(Command(resultType: "WidgetApiResource", body: "throw new System.NotImplementedException()", operationAttributes: "[AllowAnonymous]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP010")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand").And.Contain("[AllowAnonymous]");
    }

    [Fact]
    public void When_an_operation_declares_an_idempotency_key_without_retry_on_then_its_pipeline_reruns_on_a_concurrency_conflict()
    {
        // The rerun is what answers a concurrent duplicate with the first request's result, so a stored key brings it with it.
        // A missing [RetryOn(RetryOnAttribute.DbConcurrencyConflict)] used to be BPP009, a compile error.
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())", retryAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("new(\"db-concurrency-conflict\", 0)").And.Contain("ExecuteRetryingAsync(");
    }

    [Fact]
    public void When_an_operation_with_an_idempotency_key_retries_only_on_another_policy_then_the_concurrency_rerun_is_added_after_it()
    {
        // Named retry policies (#215) let an operation declare [RetryOn] for something else, which does not replay the winner
        // of two requests sent with one key. The operation's own policies come first, in the order it names them.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            retryAttribute: "[RetryOn(\"transient-db\")]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("new(\"transient-db\", 0), new(\"db-concurrency-conflict\", 0)");
    }

    [Fact]
    public void When_an_operation_with_an_idempotency_key_declares_the_concurrency_rerun_itself_then_its_times_are_kept_and_it_is_not_added_twice()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            retryAttribute: "[RetryOn(RetryOnAttribute.DbConcurrencyConflict, Times = 2)]"));

        result.Diagnostics.Should().BeEmpty();
        var pipeline = PipelineSource(result);
        pipeline.Should().Contain("new(\"db-concurrency-conflict\", 2)");
        pipeline.Split("\"db-concurrency-conflict\"").Should().HaveCount(2, "the policy is named once");
    }

    [Fact]
    public void When_an_operation_with_an_idempotency_key_has_do_not_save_changes_then_BPP009_says_it_cannot_be_rerun()
    {
        // The record is written by the pipeline's save, and the rerun needs that save to be refused: without one, neither happens.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            retryAttribute: string.Empty,
            operationAttributes: "[DoNotSaveChanges]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP009")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand").And.Contain("[DoNotSaveChanges]");
        result.Diagnostics.Should().NotContain(static d => d.Id.StartsWith("BPRT", StringComparison.Ordinal));
    }

    [Fact]
    public void When_an_operation_with_an_idempotency_key_has_no_rebus_transaction_then_BPP009_says_it_cannot_be_rerun()
    {
        // A send joins the host's transaction and would survive the refused attempt (docs/adr/2026-11-27-rerunning-an-operation-after-a-refused-save.md), so the rerun is not safe.
        var source = Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            retryAttribute: string.Empty,
            operationAttributes: "[Blueprint.Rebus.NoRebusTransaction]") + """

            namespace Blueprint.Rebus
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class NoRebusTransactionAttribute : System.Attribute { }
            }
            """;

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP009")
            .Which.GetMessage().Should().Contain("[NoRebusTransaction]");
    }

    [Fact]
    public void When_an_operation_with_an_idempotency_key_reads_a_stream_then_BPP009_says_it_cannot_be_rerun()
    {
        // A request body stream is read once, so a rerun would see it empty.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            retryAttribute: string.Empty,
            members: "public System.IO.Stream? Content { get; set; }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP009")
            .Which.GetMessage().Should().Contain("Content");
    }

    [Fact]
    public void When_the_key_property_is_named_by_a_keyword_then_the_pipeline_reads_it_escaped()
    {
        // Roslyn gives the name without the @, so the pipeline used to read operation.event, which does not compile. The
        // operation is not exposed over HTTP, as the host's header binding has the same gap (Symprex/blueprint#229).
        var result = Generate(Command(
                resultType: "WidgetApiResource",
                body: "Task.FromResult(new WidgetApiResource())",
                keyProperty: "public IdempotencyKey? @event { get; set; }")
            .Replace("[RootLink(\"/widgets\")]", string.Empty, StringComparison.Ordinal)
            .Replace("[HttpPost]", string.Empty, StringComparison.Ordinal));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("operation.@event");
    }

    [Theory]
    [InlineData("public new int IdempotencyKey { get; set; }")]
    [InlineData("public new string IdempotencyKey { get; set; } = \"\";")]
    public void When_the_operation_hides_a_base_classs_key_property_then_BPP011(string hidingMember)
    {
        // The pipeline reads operation.IdempotencyKey, which is the hiding member: an int used to fail to compile there, and a
        // string was a different property from the one [IdempotencyKey] marks.
        var result = Generate(DerivedCommand(
            baseAttributes: string.Empty,
            operationAttributes: "[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]",
            members: hidingMember));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("IdempotencyKey").And.Contain("hides");
    }

    [Fact]
    public void When_the_key_is_declared_on_a_base_class_then_the_operation_still_reruns_on_a_concurrency_conflict()
    {
        // Signature365's commands derive from base types. [RetryOn] is not inherited (Inherited = false), so one on a base
        // class used to rerun nothing and was BPP009; the key the operation inherits now brings the rerun itself.
        var result = Generate(DerivedCommand(baseAttributes: "[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]", operationAttributes: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("new(\"db-concurrency-conflict\", 0)");
    }

    [Fact]
    public void When_only_a_base_class_declares_allow_anonymous_then_the_operation_still_requires_a_caller_and_is_not_BPP010()
    {
        // [AllowAnonymous] is not inherited either: the operation still requires authentication, so its key has a caller.
        var result = Generate(DerivedCommand(baseAttributes: "[AllowAnonymous]", operationAttributes: "[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]"));

        result.Diagnostics.Should().NotContain(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        PipelineSource(result).Should().Contain("CreateIdempotentRequest(");
        DescriptorSource(result).Should().NotContain("AnonymousAccessAllowed = true");
    }

    [Fact]
    public void When_an_operation_declares_a_second_idempotency_key_then_BPP011()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            members: "[IdempotencyKey] public IdempotencyKey? OtherKey { get; set; }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand").And.Contain("more than one");
    }

    [Theory]
    [InlineData("[FromHeader(\"X-Request-Key\")]")]
    [InlineData("[FromQuery]")]
    [InlineData("[FromBody]")]
    [InlineData("[FromCookie(\"key\")]")]
    public void When_an_idempotency_key_is_bound_from_anywhere_but_the_Idempotency_Key_header_then_BPP011(string binding)
    {
        // Blueprint picks the header, the IETF draft's Idempotency-Key, so a client of any operation sends it the same way.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyAttribute: "[IdempotencyKey]\n" + binding));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("IdempotencyKey").And.Contain("Idempotency-Key header");
    }

    [Theory]
    [InlineData("[IdempotencyKey]")]
    [InlineData("[IdempotencyKey]\n[FromHeader(\"Idempotency-Key\")]")]
    [InlineData("[IdempotencyKey(Forwarded = true)]")]
    public void An_idempotency_key_is_bound_from_the_Idempotency_Key_header_with_or_without_saying_so(string keyAttribute)
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: keyAttribute));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("httpContext.Request.Headers[\"Idempotency-Key\"]");
    }

    [Fact]
    public void When_an_idempotency_key_is_not_a_string_then_BPP011()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyProperty: "public int IdempotencyKey { get; set; }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("'IdempotencyKey' is a int").And.Contain("IdempotencyKey?");
    }

    [Fact]
    public void When_an_idempotency_key_retains_for_hours_then_its_pipeline_passes_them_to_the_request()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: "[IdempotencyKey(RetainForHours = 48)]"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("CreateIdempotentRequest(context, operation.IdempotencyKey, \"IdempotencyKey\", 48)");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public void When_an_idempotency_key_retains_for_no_hours_then_BPP011(string hours)
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyAttribute: $"[IdempotencyKey(RetainForHours = {hours})]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("RetainForHours").And.Contain("positive");
    }

    [Fact]
    public void When_an_idempotency_key_retains_for_more_than_ten_years_then_BPP011()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyAttribute: "[IdempotencyKey(RetainForHours = 87601)]"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("RetainForHours").And.Contain("87600");
    }

    [Fact]
    public void When_an_idempotency_key_retains_for_exactly_ten_years_then_there_is_no_BPP011()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: "[IdempotencyKey(RetainForHours = 87600)]"));

        result.Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Blueprint.Runtime.Exec.FileStreamResult", "file or stream")]
    [InlineData("Blueprint.Runtime.Exec.PlainTextResult", "plain text")]
    [InlineData("Blueprint.Http.ProxyResult", "proxied")]
    [InlineData("Blueprint.Runtime.Exec.ResourceEventResult", "no declared resource type")]
    [InlineData("Blueprint.Http.ResourceEvent", "never recorded")]
    [InlineData("Blueprint.Model.Results<Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>, Blueprint.Runtime.Exec.FileStreamResult>", "file or stream")]
    public void When_the_declared_result_cannot_be_stored_then_BPP012(string resultType, string reason)
    {
        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("CreateWidgetCommand").And.Contain(reason);
    }

    [Theory]
    [InlineData("Blueprint.Runtime.Http.RedirectResult", "redirect")]
    [InlineData("Blueprint.Http.HttpResult", "HTTP result")]
    [InlineData("Blueprint.Model.Results<Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>, Blueprint.Runtime.Http.RedirectResult>", "redirect")]
    public void When_the_declared_result_is_never_recorded_then_a_BPP013_warning_and_the_key_still_builds(string resultType, string reason)
    {
        // Such a result is not recorded, and a repeat runs again, as shipped; refusing it would break an app's build.
        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().ContainSingle()
            .Which.Should().Match<Microsoft.CodeAnalysis.Diagnostic>(static d => d.Id == "BPP013" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
        result.Diagnostics.Single().GetMessage().Should().Contain("CreateWidgetCommand").And.Contain(reason).And.Contain("runs again");
        PipelineSource(result).Should().Contain("CreateIdempotentRequest(context, operation.IdempotencyKey, \"IdempotencyKey\")", "the key builds as it shipped");
    }

    [Theory]
    [InlineData("WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>")]
    [InlineData("Blueprint.Model.Results<Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>, Blueprint.Runtime.Exec.NotFoundResult<WidgetApiResource>>")]
    [InlineData("Blueprint.Runtime.Exec.ResourceEventResult<WidgetApiResource>")]
    [InlineData("Blueprint.Runtime.Exec.KeyOnlyResourceEventResult")]
    [InlineData("Blueprint.Runtime.Http.HttpNoContentResult")]
    [InlineData("Blueprint.Runtime.Http.HttpAcceptedResult")]
    [InlineData("Blueprint.Model.Results<Blueprint.Runtime.Exec.ResourceEventResult<WidgetApiResource>, Blueprint.Runtime.Exec.NotFoundResult<WidgetApiResource>>")]
    public void When_the_declared_result_can_be_stored_then_there_is_no_BPP012(string resultType)
    {
        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("WidgetApiResource")]
    [InlineData("Blueprint.Runtime.Exec.OkResult<WidgetApiResource>")]
    [InlineData("Blueprint.Runtime.Exec.ResourceEventResult<WidgetApiResource>")]
    public void When_the_declared_results_content_has_an_expandable_property_then_BPP012(string resultType)
    {
        // A replay is not expanded again, so the stored answer would hold the identifiers an expansion once replaced.
        var result = Generate(Command(
            resultType: resultType,
            body: "throw new System.NotImplementedException()",
            declarations: "public partial class OwnerApiResource : ApiResource { }",
            contentMembers: "public Expandable<OwnerApiResource>? Owner { get; set; }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("Expandable").And.Contain("WidgetApiResource");
    }

    [Theory]
    [InlineData("PaymentApiResource")]
    [InlineData("Blueprint.Runtime.Exec.OkResult<PaymentApiResource>")]
    [InlineData("IPayment")]
    public void When_the_declared_results_content_is_abstract_or_an_interface_then_BPP012(string resultType)
    {
        // The record is written as the content's run-time type and read back as the declared one, which cannot be made from
        // an abstract class or an interface: every repeat used to answer a 500 for the whole retention.
        var result = Generate(Command(
            resultType: resultType,
            body: "throw new System.NotImplementedException()",
            declarations: "public abstract partial class PaymentApiResource : ApiResource { } public interface IPayment { }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("abstract class or an interface");
    }

    [Theory]
    [InlineData("System.Collections.Generic.IEnumerable<WidgetApiResource>")]
    [InlineData("System.Collections.Generic.IReadOnlyList<WidgetApiResource>")]
    public void When_the_declared_results_content_is_a_collection_interface_then_it_can_be_replayed(string resultType)
    {
        // JSON reads a collection interface back as a list, so it is not refused with the other interfaces.
        var result = Generate(Command(resultType: resultType, body: "throw new System.NotImplementedException()"));

        result.Diagnostics.Should().NotContain(static d => d.Id == "BPP012");
    }

    [Fact]
    public void When_the_declared_union_has_more_than_one_content_type_then_BPP012()
    {
        var result = Generate(Command(
            resultType: "Blueprint.Model.Results<Blueprint.Runtime.Exec.CreatedResult<WidgetApiResource>, Blueprint.Runtime.Exec.OkResult<OwnerApiResource>>",
            body: "throw new System.NotImplementedException()",
            declarations: "public partial class OwnerApiResource : ApiResource { }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP012")
            .Which.GetMessage().Should().Contain("more than one content type");
    }

    [Fact]
    public void A_stored_keys_descriptor_documents_the_idempotency_400_and_422()
    {
        var result = Generate(Command(resultType: "WidgetApiResource", body: "Task.FromResult(new WidgetApiResource())"));

        result.Diagnostics.Should().BeEmpty();
        DescriptorSource(result).Should().Contain("new global::Blueprint.Model.OperationProblemExample(\"Invalid idempotency key\", \"idempotency_key_invalid\")")
            .And.Contain("new global::Blueprint.Model.OperationProblemExample(\"Idempotency key reused for a different request\", \"idempotency_key_reused\")")
            .And.NotContain("global::Blueprint.Runtime.", "a contract assembly may reference Blueprint.Runtime.Model alone");
    }

    [Fact]
    public void A_forwarded_key_is_neither_looked_up_nor_recorded_and_needs_no_store()
    {
        // A hand-written forward binds the key and sends it on to the operation that stores it (Signature365 #8054). With no
        // [RetryOn], none of BPP009 to BPP012 fire, and no IdempotencyStoreRequired means the startup check asks for no store.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: "[IdempotencyKey(Forwarded = true)]",
            retryAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().NotContain("idempotentRequest").And.NotContain("IdempotencyRecord");
        DescriptorSource(result).Should().NotContain("IdempotencyStoreRequired");
    }

    [Fact]
    public void A_forwarded_keys_descriptor_documents_the_idempotency_400_and_422_it_passes_back()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: "[IdempotencyKey(Forwarded = true)]",
            retryAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        DescriptorSource(result).Should().Contain("new global::Blueprint.Model.OperationProblemExample(\"Invalid idempotency key\", \"idempotency_key_invalid\")")
            .And.Contain("new global::Blueprint.Model.OperationProblemExample(\"Idempotency key reused for a different request\", \"idempotency_key_reused\")")
            .And.NotContain("global::Blueprint.Runtime.", "a contract assembly may reference Blueprint.Runtime.Model alone");
    }

    [Fact]
    public async Task A_forwarded_keys_descriptor()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: "[IdempotencyKey(Forwarded = true)]",
            retryAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();

        await Verify(DescriptorSource(result))
            .UseDirectory("Snapshots");
    }

    [Fact]
    public async Task An_IdempotencyKey_property_is_bound_from_the_header_through_the_keys_own_check_and_stored()
    {
        // #250: the value type is a key the pipeline stores as it stores a string one, but its header is read by the key's
        // own check, which answers a header that is not a key with the idempotency 400 rather than a binding failure.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyProperty: "public IdempotencyKey? IdempotencyKey { get; set; }"));

        result.Diagnostics.Should().BeEmpty();

        await Verify(PipelineSource(result))
            .UseDirectory("Snapshots");
    }

    [Theory]
    [InlineData("[IdempotencyKey]")]
    [InlineData("[IdempotencyKey]\n[FromHeader(\"Idempotency-Key\")]")]
    [InlineData("[IdempotencyKey(Forwarded = true)]")]
    public void An_IdempotencyKey_property_is_read_from_its_header_by_the_keys_check_with_or_without_saying_so(string keyAttribute)
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: keyAttribute,
            keyProperty: "public IdempotencyKey? IdempotencyKey { get; set; }"));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("operation.IdempotencyKey = BindIdempotencyKeyHeader(")
            .And.NotContain("BindHeaderValue(", "a binding failure is not the idempotency 400");
    }

    [Fact]
    public void A_forwarded_IdempotencyKey_is_checked_before_anything_is_forwarded_and_is_neither_looked_up_nor_recorded()
    {
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "Task.FromResult(new WidgetApiResource())",
            keyAttribute: "[IdempotencyKey(Forwarded = true)]",
            keyProperty: "public IdempotencyKey? IdempotencyKey { get; set; }",
            retryAttribute: string.Empty));

        result.Diagnostics.Should().BeEmpty();
        PipelineSource(result).Should().Contain("ValidateForwardedIdempotencyKey(context, operation.IdempotencyKey);")
            .And.NotContain("idempotentRequest");
        DescriptorSource(result).Should().NotContain("IdempotencyStoreRequired");
    }

    [Fact]
    public void When_an_IdempotencyKey_is_not_nullable_then_BPP011_asks_for_IdempotencyKey_nullable()
    {
        // A request without a key leaves a non-nullable key default(IdempotencyKey), which is no key and has no value.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyProperty: "public IdempotencyKey IdempotencyKey { get; set; }"));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("IdempotencyKey?");
    }

    [Theory]
    [InlineData("[IdempotencyKey(Forwarded = true)]")]
    [InlineData("[IdempotencyKey(Forwarded = true, Required = true)]")]
    public void When_a_forwarded_IdempotencyKey_is_not_nullable_then_BPP011_asks_for_IdempotencyKey_nullable(string keyAttribute)
    {
        // A forwarded key is neither looked up nor recorded, but a request without one would still reach the handler as
        // default(IdempotencyKey), with no value, unchecked even when Required.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyAttribute: keyAttribute,
            keyProperty: "public IdempotencyKey IdempotencyKey { get; set; }",
            retryAttribute: string.Empty));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("IdempotencyKey?");
    }

    [Theory]
    [InlineData("[IdempotencyKey]", "[System.ComponentModel.DataAnnotations.StringLength(64, MinimumLength = 16)]")]
    [InlineData("[IdempotencyKey]", "[System.ComponentModel.DataAnnotations.MaxLength(1000)]")]
    [InlineData("[IdempotencyKey]", "[System.ComponentModel.DataAnnotations.MinLength(8)]")]
    [InlineData("[IdempotencyKey(Forwarded = true)]", "[System.ComponentModel.DataAnnotations.StringLength(64)]")]
    public void When_an_idempotency_key_declares_lengths_of_its_own_then_BPP011(string keyAttribute, string lengthAttribute)
    {
        // A key's lengths are IdempotencyKey's, 1 to 255. A length attribute's validation casts the value to a string,
        // which an IdempotencyKey is not, so it would answer every request with a key with a 500.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyAttribute: keyAttribute + "\n" + lengthAttribute,
            retryAttribute: string.Empty));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("'IdempotencyKey' has").And.Contain("1 to 255");
    }

    [Theory]
    [InlineData("[IdempotencyKey]", "public string IdempotencyKey { get; set; } = \"\";")]
    [InlineData("[IdempotencyKey]", "public string? IdempotencyKey { get; set; }")]
    [InlineData("[IdempotencyKey(Forwarded = true)]", "public string? IdempotencyKey { get; set; }")]
    public void When_an_idempotency_key_is_a_string_then_BPP011_asks_for_IdempotencyKey_nullable(string keyAttribute, string keyProperty)
    {
        // A key is an IdempotencyKey? only (#250): a string key, which 3.4.0 allowed, no longer compiles.
        var result = Generate(Command(
            resultType: "WidgetApiResource",
            body: "throw new System.NotImplementedException()",
            keyAttribute: keyAttribute,
            keyProperty: keyProperty,
            retryAttribute: string.Empty));

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPP011")
            .Which.GetMessage().Should().Contain("'IdempotencyKey' is a string").And.Contain("IdempotencyKey?");
    }

    private static string Command(
        string resultType,
        string body,
        string keyAttribute = "[IdempotencyKey]",
        string operationAttributes = "",
        string retryAttribute = "[RetryOn(RetryOnAttribute.DbConcurrencyConflict)]",
        string members = "",
        string keyProperty = "public IdempotencyKey? IdempotencyKey { get; set; }",
        string declarations = "",
        string contentMembers = "")
    {
        return $$"""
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

                    {{contentMembers}}
                }

                {{declarations}}

                [RootLink("/widgets")]
                [HttpPost]
                {{retryAttribute}}
                {{operationAttributes}}
                public partial class CreateWidgetCommand : ICommand<{{resultType}}>
                {
                    {{keyAttribute}}
                    {{keyProperty}}

                    public string Name { get; set; } = "";

                    {{members}}

                    public static Task<{{resultType}}> HandleAsync(CreateWidgetCommand operation) => {{body}};
                }
            }
            """;
    }

    private static string DerivedCommand(string baseAttributes, string operationAttributes, string members = "")
    {
        return $$"""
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

                {{baseAttributes}}
                public abstract class WidgetCommandBase
                {
                    [IdempotencyKey]
                    [FromHeader("Idempotency-Key")]
                    public IdempotencyKey? IdempotencyKey { get; set; }
                }

                [RootLink("/widgets")]
                [HttpPost]
                {{operationAttributes}}
                public partial class CreateWidgetCommand : WidgetCommandBase, ICommand<WidgetApiResource>
                {
                    public string Name { get; set; } = "";

                    {{members}}

                    public static Task<WidgetApiResource> HandleAsync(CreateWidgetCommand operation) => Task.FromResult(new WidgetApiResource());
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
