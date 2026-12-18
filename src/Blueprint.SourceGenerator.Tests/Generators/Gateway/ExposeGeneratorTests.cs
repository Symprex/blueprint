using System.Collections.Immutable;
using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.App;
using Blueprint.SourceGenerator.Generators.Clients;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Blueprint.SourceGenerator.Tests.Generators.Gateway;

/// <summary>
/// <c>[Expose&lt;TInner&gt;]</c> (Symprex/blueprint#65, D9, D12 and D25): an operation declared as
/// <c>[Expose&lt;Inner.X&gt;] partial class X : IQuery&lt;R&gt;;</c> gets its inner operation's properties from the shared
/// operation property model, which every generator builds from its own compilation and the descriptor generator emits into
/// the partial, and a handler the pipeline generator synthesises to forward a fresh inner operation through the
/// <c>[BlueprintClient]</c> that includes it.
/// </summary>
public class ExposeGeneratorTests
{
    private const string InnerSource = """
        namespace Inner
        {
            using System.ComponentModel.DataAnnotations;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            public class WidgetResult : ApiResource
            {
                public string Id { get; set; } = "";
            }

            [RootLink("/widgets/{Id}")]
            [HttpGet]
            public partial class GetWidgetQuery : IQuery<WidgetResult>
            {
                /// <summary>The widget to get.</summary>
                [Required]
                public string Id { get; set; } = "";

                /// <summary>How many revisions to include.</summary>
                [Range(1, 10)]
                public int Revisions { get; set; } = 1;

                /// <summary>The region to read from.</summary>
                [FromHeader("X-Region")]
                public string? Region { get; set; }

                [System.Obsolete("Use Region.")]
                public string? Zone { get; set; }

                public string ComputedOnly => this.Id + this.Region;
            }
        }
        """;

    private const string ClientSource = """
        namespace Gateway
        {
            using Blueprint.HttpClient;

            [BlueprintClient]
            [BlueprintClientInclude(typeof(Inner.GetWidgetQuery))]
            public partial class WidgetApi;
        }
        """;

    private const string GatewaySource = """
        namespace Gateway
        {
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            [Expose<Inner.GetWidgetQuery>]
            [AllowAnonymous]
            [RootLink("/gateway/widgets/{Id}")]
            [HttpGet]
            public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>;
        }
        """;

    private const string AppSource = """
        namespace Gateway
        {
            using Blueprint.Model;

            [BlueprintAppScan]
            public partial class GatewayApp : BlueprintApp;
        }
        """;

    private const string CredentialSource = """
        namespace Gateway
        {
            using Blueprint.HttpClient;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;
            using Blueprint.Runtime.Exec;

            public sealed class TenantTokenStrategy : IUpstreamCredentialStrategy
            {
                public IUpstreamCredential CreateCredential(ApiOperationContext context, IOperation inner, UpstreamCredentialAttribute attribute)
                {
                    return new BearerTokenCredential("exchanged");
                }
            }

            public sealed class TenantTokenAttribute : UpstreamCredentialAttribute<TenantTokenStrategy>
            {
                public string? TenantIdProperty { get; set; }
            }
        }
        """;

    private const string CredentialGatewaySource = """
        namespace Gateway
        {
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            [Expose<Inner.GetWidgetQuery>]
            [AllowAnonymous]
            [RootLink("/gateway/widgets/{Id}")]
            [HttpGet]
            [TenantToken(TenantIdProperty = nameof(Inner.GetWidgetQuery.Region))]
            [TranslateError("widget_gone", nameof(WidgetMissing))]
            public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>
            {
                public static readonly Blueprint.ApiExceptionFactory WidgetMissing = new("Widget missing", "widget_missing", 404);

                public static readonly string NotAFactory = "";

                public Blueprint.ApiExceptionFactory InstanceFactory => WidgetMissing;

                public static Blueprint.ApiExceptionFactory SetterOnlyFactory { set { } }
            }
        }
        """;

    private const string CommandInnerSource = """
        namespace Inner
        {
            using System.Collections.Generic;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            public class WidgetResult : ApiResource
            {
                public string Id { get; set; } = "";
            }

            [RootLink("/widgets/{Id}/tags")]
            [HttpPost]
            public partial class TagWidgetCommand : ICommand<WidgetResult>
            {
                public string Id { get; set; } = "";

                public string Name { get; set; } = "untitled";

                public int Weight { get; set; } = 1;

                public List<string> Tags { get; set; } = new();

                public Dictionary<string, string>? Labels { get; set; } = new();
            }
        }
        """;

    private const string CommandClientSource = """
        namespace Gateway
        {
            using Blueprint.HttpClient;

            [BlueprintClient]
            [BlueprintClientInclude(typeof(Inner.TagWidgetCommand))]
            public partial class WidgetApi;
        }
        """;

    private const string CommandGatewaySource = """
        namespace Gateway
        {
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            [Expose<Inner.TagWidgetCommand>]
            [AllowAnonymous]
            [RootLink("/gateway/widgets/{Id}/tags")]
            [HttpPost]
            public partial class TagGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
        }
        """;

    private static readonly Lazy<MetadataReference> _innerContract = new(
        static () => TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(InnerSource, "InnerContract"));

    [Fact]
    public void The_model_of_an_exposed_operation_is_its_inner_operations_public_settable_properties_that_are_not_obsolete()
    {
        var gateway = CreateCompilation([GatewaySource]).GetTypeByMetadataName("Gateway.GetGatewayWidgetQuery")!;

        var model = OperationPropertyModelBuilder.Build(gateway);

        model.Exposed!.MetadataName.Should().Be("Inner.GetWidgetQuery");
        model.Properties.Select(static p => (p.Name, p.TypeName, p.Origin)).Should().Equal(
            ("Id", "string", OperationPropertyOrigin.Contributed),
            ("Revisions", "int", OperationPropertyOrigin.Contributed),
            ("Region", "string?", OperationPropertyOrigin.Contributed));
        model.Properties[0].Attributes.Should().Equal("global::System.ComponentModel.DataAnnotations.RequiredAttribute");
        model.Properties[1].Attributes.Should().Equal("global::System.ComponentModel.DataAnnotations.RangeAttribute(1, 10)");
        model.Properties[2].Attributes.Should().Equal("global::Blueprint.Model.Attributes.FromHeaderAttribute(\"X-Region\")");
        model.Properties.Should().OnlyContain(static p => p.Location != null && p.Location.FilePath == "Gateway.cs");
    }

    [Fact]
    public void The_model_is_equal_when_built_again_from_a_new_compilation_of_the_same_source()
    {
        var first = OperationPropertyModelBuilder.Build(CreateCompilation([GatewaySource]).GetTypeByMetadataName("Gateway.GetGatewayWidgetQuery")!);
        var second = OperationPropertyModelBuilder.Build(CreateCompilation([GatewaySource]).GetTypeByMetadataName("Gateway.GetGatewayWidgetQuery")!);

        second.Should().Be(first);
        second.GetHashCode().Should().Be(first.GetHashCode());
    }

    [Fact]
    public void A_property_the_exposing_operation_declares_wins_over_the_contributed_one()
    {
        var gatewaySource = GatewaySource.Replace(
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>;",
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult> { public int Revisions { get; set; } = 3; }",
            StringComparison.Ordinal);
        var gateway = CreateCompilation([gatewaySource]).GetTypeByMetadataName("Gateway.GetGatewayWidgetQuery")!;

        OperationPropertyModelBuilder.Build(gateway).Properties.Select(static p => (p.Name, p.Origin)).Should().Equal(
            ("Revisions", OperationPropertyOrigin.Declared),
            ("Id", OperationPropertyOrigin.Contributed),
            ("Region", OperationPropertyOrigin.Contributed));
    }

    [Fact]
    public void Every_generator_together_compiles_the_exposed_operation_and_its_forward_and_a_second_run_is_cached()
    {
        // The pipeline generator binds and forwards the contributed properties without seeing the descriptor generator's
        // partial, so its output compiles only because both read the same model.
        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource]);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();

        var properties = run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs");
        properties.Should().Contain("[global::System.ComponentModel.DataAnnotations.RequiredAttribute]")
            .And.Contain("public string Id { get; set; } = __blueprintReadExposedDefaults(true).Id;")
            .And.Contain("public int Revisions { get; set; } = __blueprintReadExposedDefaults(false).Revisions;")
            .And.Contain("[global::Blueprint.Model.Attributes.FromHeaderAttribute(\"X-Region\")]")
            .And.Contain("/// <inheritdoc cref=\"global::Inner.GetWidgetQuery.Id\"/>")
            .And.NotContain("Zone")
            .And.NotContain("ComputedOnly");

        var descriptor = run.Source("Gateway.GetGatewayWidgetQuery_Descriptor.g.cs");
        descriptor.Should().Contain("new global::Blueprint.Model.OperationPropertyBindingEntry(\"Id\", global::Blueprint.Model.PropertyBindingSource.Route")
            .And.Contain("new global::Blueprint.Model.OperationPropertyBindingEntry(\"Revisions\", global::Blueprint.Model.PropertyBindingSource.Query")
            .And.Contain("new global::Blueprint.Model.OperationPropertyBindingEntry(\"Region\", global::Blueprint.Model.PropertyBindingSource.Header");

        // Op.Http: the route value and the GET's query string both come from the contributed properties.
        descriptor.Should().Contain("global::System.Uri.EscapeDataString(typed.Id)").And.Contain("\"revisions\"");

        var pipeline = run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs");
        pipeline.Should().Contain("new global::Inner.GetWidgetQuery")
            .And.Contain("Id = operation.Id")
            .And.Contain("Revisions = operation.Revisions")
            .And.Contain("Region = operation.Region")
            .And.Contain("ForwardAsync<global::Inner.GetWidgetQuery, global::Inner.WidgetResult>")
            .And.Contain("global::Blueprint.HttpClient.BlueprintClientTransport.Create<global::Gateway.WidgetApi>")
            .And.NotContain("Zone =");

        run.DescriptorAndAppReplayedFromCache.Should().BeTrue();
    }

    [Fact]
    public void An_exposed_operation_streaming_a_ProxyResult_disposes_the_upstream_response_with_the_request_before_its_save()
    {
        // A failed save replaces the forward's ProxyResult, so the response it owns is registered for disposal with the
        // request before the save runs. A generated forward used to skip that registration.
        const string proxySource = """
            namespace Gateway
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [Expose<Inner.GetWidgetQuery>]
                [AllowAnonymous]
                [RootLink("/gateway/widgets/{Id}/raw")]
                [HttpGet]
                public partial class GetGatewayWidgetRawQuery : IQuery<Blueprint.Http.ProxyResult>;
            }
            """;

        var run = RunAllGenerators([ClientSource, proxySource, AppSource]);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();

        var pipeline = run.Source("Gateway.GetGatewayWidgetRawQueryExecutorPipeline.g.cs");
        pipeline.Should().Contain("ForwardAsync<global::Inner.GetWidgetQuery, global::Blueprint.Http.ProxyResult>")
            .And.Contain("Blueprint.Runtime.Exec.PipelineHelpers.DisposeWithRequest(context, handlerResult);")
            .And.Contain("SaveUnitOfWorkAsync(");
        pipeline.IndexOf("DisposeWithRequest(", StringComparison.Ordinal)
            .Should().BeLessThan(pipeline.IndexOf("SaveUnitOfWorkAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void When_an_exposed_operation_with_a_stream_retries_on_conflict_then_BPRT004()
    {
        // The stream is contributed by the inner operation, not declared on the exposing one. HTTP binding hands it the
        // request body, which a rerun would read at its end.
        const string innerSource = """
            namespace Inner
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [RootLink("/widgets/{Id}/content")]
                [HttpPost]
                public class UploadResult : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                public partial class UploadWidgetContentCommand : ICommand<UploadResult>
                {
                    public string Id { get; set; } = "";

                    public System.IO.Stream Content { get; set; } = System.IO.Stream.Null;
                }
            }
            """;
        const string clientSource = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.UploadWidgetContentCommand))]
                public partial class WidgetContentApi;
            }
            """;
        const string gatewaySource = """
            namespace Gateway
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [Expose<Inner.UploadWidgetContentCommand>]
                [AllowAnonymous]
                [RootLink("/gateway/widgets/{Id}/content")]
                [HttpPost]
                [Blueprint.Retry.RetryOn("db-concurrency-conflict")]
                public partial class UploadGatewayWidgetContentCommand : ICommand<Inner.UploadResult>;
            }
            """;
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(innerSource, "UploadContract");

        var run = RunAllGenerators([clientSource, gatewaySource, AppSource], contract);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPRT004", "the generators reported {0}", string.Join(" | ", run.GeneratorDiagnostics.Select(static d => d.Id + ": " + d.GetMessage())))
            .Which.GetMessage().Should().Contain("UploadGatewayWidgetContentCommand").And.Contain("Content");
    }

    [Fact]
    public async Task The_generated_forward_and_emitted_properties_match_the_snapshot()
    {
        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource]);

        run.EmitErrors.Should().BeEmpty();

        await Verify(string.Join(
                "\n",
                new[] { "Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs", "Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs" }
                    .Select(hint => hint + ":\n\n" + run.Source(hint))))
            .UseDirectory("Snapshots");
    }

    [Fact]
    public void The_descriptor_and_emitted_properties_follow_an_edit_to_an_inner_operation_in_another_file()
    {
        // An edit to the inner operation leaves the exposing operation's own file untouched, so a step keyed on that file
        // alone would keep a stale descriptor (the property model is part of WithDeclarationChecksums' key).
        var innerInSource = InnerSource;
        var updatedInner = InnerSource.Replace(
            "public string ComputedOnly",
            "/// <summary>The colour.</summary>\n            public string? Colour { get; set; }\n\n            public string ComputedOnly",
            StringComparison.Ordinal);

        var result = TestHelpers.CompileWithTrackedGeneratorsAfterEdit(
            [TestHelpers.CreateTrackedGenerator<OperationDescriptorSourceGenerator>()],
            [innerInSource, GatewaySource],
            [updatedInner, GatewaySource],
            ["Inner.cs", "Gateway.cs"]);

        result.Updated.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GetChangedGeneratedSourceHintNames(nameof(OperationDescriptorSourceGenerator)).Should().Contain(
        [
            "Gateway.GetGatewayWidgetQuery_Descriptor.g.cs",
            "Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs",
        ]);
        Updated(result, "Gateway.GetGatewayWidgetQuery_Descriptor.g.cs").Should().Contain("OperationPropertyBindingEntry(\"Colour\"");
        Updated(result, "Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().Contain("public string? Colour { get; set; }");
    }

    [Fact]
    public void A_required_inner_property_is_emitted_required_and_the_inner_defaults_are_made_without_setting_it()
    {
        var inner = InnerSource.Replace("public string Id { get; set; } = \"\";", "public required string Id { get; set; }", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();
        var properties = run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs");
        properties.Should().Contain("public required string Id { get; set; } = __blueprintReadExposedDefaults(true).Id;")
            .And.Contain("global::System.Activator.CreateInstance(typeof(global::Inner.GetWidgetQuery))");
    }

    [Fact]
    public void A_required_inner_property_with_an_initialiser_starts_from_that_initialiser()
    {
        // The inner pipeline makes such an operation with Activator.CreateInstance, so its initialiser runs and an omitted
        // value stays 1. The exposed property used to have no initialiser, and the defaults instance set every required
        // member to default, so an omitted value was forwarded as 0.
        var inner = InnerSource.Replace("public int Revisions { get; set; } = 1;", "public required int Revisions { get; set; } = 1;", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();
        var properties = run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs");
        properties.Should().Contain("public required int Revisions { get; set; } = __blueprintReadExposedDefaults(false).Revisions;")
            .And.Contain("(global::Inner.GetWidgetQuery)global::System.Activator.CreateInstance(typeof(global::Inner.GetWidgetQuery))!")
            .And.NotContain("Revisions = default!");
    }

    [Fact]
    public void An_internal_validation_attribute_the_gateway_can_access_is_carried_onto_the_contributed_property()
    {
        // Only public attributes used to be copied, so an internal one was dropped even where InternalsVisibleTo lets the
        // gateway use it, and the gateway never ran that rule before forwarding.
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(WithInternalValidation(InnerSource, visibleToGateway: true), "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().Contain("[global::Inner.EvenAttribute]");
    }

    [Fact]
    public void When_an_inner_validation_attribute_is_inaccessible_to_the_gateway_then_BPGW018_is_reported()
    {
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(WithInternalValidation(InnerSource, visibleToGateway: false), "InnerContract");

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([GatewaySource], additionalReferences: [contract]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW018").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("EvenAttribute").And.Contain("Revisions");
        Located(diagnostic).Should().Be("Expose<Inner.GetWidgetQuery>");
    }

    [Fact]
    public async Task An_exposed_commands_json_body_reads_and_per_instance_defaults_match_the_snapshot()
    {
        // Symprex/blueprint#152: the contributed properties are read from the body by Blueprint's own generated population,
        // never through the app's serializer context, and a mutable default is created for each instance.
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(CommandInnerSource, "InnerContract");

        var run = RunAllGenerators([CommandClientSource, CommandGatewaySource, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();
        await Verify(string.Join(
                "\n",
                new[] { "Gateway.TagGatewayWidgetCommand_ExposedProperties.g.cs", "Gateway.TagGatewayWidgetCommandExecutorPipeline.g.cs" }
                    .Select(hint => hint + ":\n\n" + run.Source(hint))))
            .UseDirectory("Snapshots");
    }

    [Theory]
    [InlineData("[HttpDelete]", "", "HttpDelete")]
    [InlineData("[HttpPut]", "", "HttpPut")]
    [InlineData("[HttpPatch]", "", "HttpPatch")]
    [InlineData("[HttpMethod(\"delete\")]", "", "HttpDelete")]
    [InlineData("", "", "HttpPost")]
    [InlineData("[HttpDelete]", "[HttpPost]", "HttpPost")]
    [InlineData("[HttpDelete]", "[HttpPut]", "HttpPut")]
    public void An_exposed_operation_takes_its_inner_operations_HTTP_method_unless_it_declares_its_own(string innerMethod, string gatewayMethod, string expected)
    {
        // Symprex/blueprint#190: an exposed command that declared no method used to be published as POST, whatever its inner
        // operation's, so an exposed delete appeared in the gateway's OpenAPI document and links as a POST.
        var inner = CommandInnerSource.Replace("[HttpPost]", innerMethod, StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");
        var gateway = CommandGatewaySource.Replace("[HttpPost]", gatewayMethod, StringComparison.Ordinal);

        var run = RunAllGenerators([CommandClientSource, gateway, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.TagGatewayWidgetCommand_Descriptor.g.cs")
            .Should().Contain($"this.SetFeatureData(global::Blueprint.Model.WellKnownFeatureData.{expected});");
    }

    [Theory]
    [InlineData("[Expose<Loop>] public partial class Loop : ICommand;")]
    [InlineData("[Expose<Pong>] public partial class Ping : ICommand; [Expose<Ping>] public partial class Pong : ICommand;")]
    public void An_exposure_cycle_with_no_HTTP_method_takes_the_convention(string declarations)
    {
        var compilation = CreateCompilation(["namespace Gateway { using Blueprint.Model; using Blueprint.Model.Attributes; " + declarations + " }"]);

        foreach (var type in compilation.GetSymbolsWithName(static _ => true, SymbolFilter.Type).OfType<INamedTypeSymbol>())
        {
            Blueprint.SourceGenerator.Modules.OperationHttpMethodResolver.Resolve(type).Methods.Should().Equal("POST");
        }
    }

    [Fact]
    public void The_descriptor_follows_an_edit_to_the_inner_operations_HTTP_method_in_another_file()
    {
        // The inherited method is not in the exposing operation's file or its property model, so WithDeclarationChecksums'
        // key has to carry it, or an inner [HttpDelete] changed to [HttpPut] would leave the gateway's descriptor a DELETE.
        // The driver is reused and only the contract reference is replaced, as a rebuilt contract project is, so the
        // gateway's syntax tree is the one the driver cached.
        var gateway = CommandGatewaySource.Replace("[HttpPost]", string.Empty, StringComparison.Ordinal);
        var deleting = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(
            CommandInnerSource.Replace("[HttpPost]", "[HttpDelete]", StringComparison.Ordinal), "InnerContract");
        var putting = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(
            CommandInnerSource.Replace("[HttpPost]", "[HttpPut]", StringComparison.Ordinal), "InnerContract");
        var before = CreateCompilation([CommandClientSource, gateway], deleting);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new OperationDescriptorSourceGenerator().AsSourceGenerator()],
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));

        driver = driver.RunGenerators(before);
        Descriptor(driver).Should().Contain("WellKnownFeatureData.HttpDelete);");
        driver = driver.RunGenerators(before.ReplaceReference(deleting, putting));

        Descriptor(driver).Should().Contain("this.SetFeatureData(global::Blueprint.Model.WellKnownFeatureData.HttpPut);");

        static string Descriptor(GeneratorDriver driver) => driver.GetRunResult().Results.Single().GeneratedSources
            .Single(static s => s.HintName == "Gateway.TagGatewayWidgetCommand_Descriptor.g.cs").SourceText.ToString();
    }

    [Fact]
    public void When_a_declared_property_of_another_type_leaves_a_required_inner_member_unset_then_BPGW019_is_reported()
    {
        // The forward used to leave the required member out of its initialiser, which did not compile (CS9035).
        var inner = InnerSource.Replace("public int Revisions { get; set; } = 1;", "public required int Revisions { get; set; } = 1;", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");
        var gateway = GatewaySource.Replace(
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>;",
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult> { public string Revisions { get; set; } = \"1\"; }",
            StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, gateway, AppSource], contract);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW019").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("Revisions");
        run.EmitErrors.Should().NotContain(static e => e.Contains("CS9035", StringComparison.Ordinal));
    }

    [Fact]
    public void A_contributed_cross_property_rule_whose_dependency_the_gateway_redeclares_compiles()
    {
        // The rule's dependency used to be resolved on the inner operation (bool Enabled), so the generated comparison
        // read the gateway's string Enabled as a bool and did not compile.
        var inner = InnerSource.Replace(
            "public string ComputedOnly",
            "public bool Enabled { get; set; }\n\n            [Blueprint.Validation.RequiredIf(nameof(Enabled), true)]\n            public string? Name { get; set; }\n\n            public string ComputedOnly",
            StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");
        var gateway = GatewaySource.Replace(
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>;",
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult> { public string Enabled { get; set; } = \"\"; }",
            StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, gateway, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
    }

    [Fact]
    public void When_an_inner_attribute_names_a_type_the_gateway_cannot_access_then_BPGW018_is_reported_and_it_is_not_emitted()
    {
        // The attribute class was the only thing checked, so [JsonConverter(typeof(InternalConverter))] was emitted and
        // the partial failed with CS0122.
        var inner = InnerSource.Replace(
            "[FromHeader(\"X-Region\")]",
            "[FromHeader(\"X-Region\")]\n        [System.Text.Json.Serialization.JsonConverter(typeof(RegionConverter))]",
            StringComparison.Ordinal) + """

            namespace Inner
            {
                internal sealed class RegionConverter : System.Text.Json.Serialization.JsonConverter<string>
                {
                    public override string? Read(ref System.Text.Json.Utf8JsonReader reader, System.Type typeToConvert, System.Text.Json.JsonSerializerOptions options) => reader.GetString();

                    public override void Write(System.Text.Json.Utf8JsonWriter writer, string value, System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue(value);
                }
            }
            """;
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW018").Which;
        diagnostic.GetMessage().Should().Contain("JsonConverterAttribute").And.Contain("Region");
        run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().NotContain("RegionConverter");
        run.EmitErrors.Should().NotContain(static e => e.Contains("CS0122", StringComparison.Ordinal));
    }

    [Fact]
    public void When_an_inner_property_has_no_public_getter_then_BPGW020_is_reported_and_the_partial_still_compiles()
    {
        // The emitted property used to start from the inner defaults instance whatever the inner getter, which does not
        // compile for a private getter (CS0271) or none (CS0154). Its default cannot be read at all, so forwarding it would
        // replace the inner operation's own ("west") with the type's default whenever the caller omits it.
        var inner = InnerSource.Replace(
            "public string ComputedOnly",
            "public string Secret { private get; set; } = \"west\";\n\n            public string WriteOnly { set { } }\n\n            public string ComputedOnly",
            StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW020").Which;
        diagnostic.GetMessage().Should().Contain("Secret").And.Contain("WriteOnly").And.Contain("GetWidgetQuery");
        run.EmitErrors.Should().NotContain(static e => e.Contains("CS0271", StringComparison.Ordinal) || e.Contains("CS0154", StringComparison.Ordinal));
        var properties = run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs");
        properties.Should().Contain("public string Secret { get; set; } = default!;")
            .And.Contain("public string WriteOnly { get; set; } = default!;")
            .And.NotContain(".Secret;")
            .And.NotContain(".WriteOnly;");
    }

    [Fact]
    public void When_a_declared_property_the_forward_copies_has_no_public_getter_then_BPGW020_is_reported()
    {
        // The forward used to read operation.Region from the pipeline whatever its getter, which does not compile (CS0271).
        var gateway = GatewaySource.Replace(
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>;",
            "public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult> { public string? Region { private get; set; } }",
            StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, gateway, AppSource]);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW020").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("Region");
        run.EmitErrors.Should().NotContain(static e => e.Contains("CS0271", StringComparison.Ordinal));
    }

    [Fact]
    public void A_narrow_numeric_attribute_argument_keeps_its_type_on_the_contributed_property()
    {
        // A short, byte, sbyte, ushort or double constant used to be rendered as a bare literal, which an object[] or object
        // parameter boxes as an int, so [DeniedValues((short)1)] no longer denied a short 1.
        var inner = InnerSource.Replace(
            "public string ComputedOnly",
            "[DeniedValues((short)1, (byte)2, (sbyte)3, (ushort)4, 5.0)]\n            public short Level { get; set; }\n\n            public string ComputedOnly",
            StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();

        // What the compiler makes of the emitted attribute is what the runtime reads.
        var level = (IPropertySymbol)run.Output.GetTypeByMetadataName("Gateway.GetGatewayWidgetQuery")!.GetMembers("Level").Single();
        var denied = level.GetAttributes().Single(static a => a.AttributeClass!.Name == "DeniedValuesAttribute").ConstructorArguments.Single();
        denied.Values.Select(static v => v.Value!.GetType()).Should().Equal(typeof(short), typeof(byte), typeof(sbyte), typeof(ushort), typeof(double));
    }

    [Fact]
    public void A_required_field_a_SetsRequiredMembers_constructor_initialises_is_not_BPGW019()
    {
        // BPGW019 used to be reported for every required member the forward does not set, though `new TInner { … }` calls
        // a constructor that sets them all.
        var inner = InnerSource.Replace(
            "public string ComputedOnly",
            "public required string Code;\n\n            [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]\n            public GetWidgetQuery() { this.Code = \"x\"; }\n\n            public string ComputedOnly",
            StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs").Should().Contain("new global::Inner.GetWidgetQuery {");
    }

    [Fact]
    public void Each_exposed_operation_instance_starts_from_a_fresh_inner_default()
    {
        // The defaults used to be read from one static inner instance, so a per-construction default (Guid.NewGuid(),
        // DateTimeOffset.UtcNow, a new list) was the same for every exposed operation for the life of the process.
        var inner = InnerSource.Replace(
            "public string ComputedOnly",
            "public System.Guid Token { get; set; } = System.Guid.NewGuid();\n\n            public string ComputedOnly",
            StringComparison.Ordinal);
        var innerImage = EmitWithDescriptors(inner);

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], MetadataReference.CreateFromImage(innerImage));

        run.EmitErrors.Should().BeEmpty();
        using var gateway = new MemoryStream();
        run.Output.Emit(gateway).Success.Should().BeTrue();

        var context = new InMemoryLoadContext(("InnerContract", innerImage));
        var type = context.LoadFromStream(new MemoryStream(gateway.ToArray())).GetType("Gateway.GetGatewayWidgetQuery", throwOnError: true)!;
        var token = type.GetProperty("Token")!;
        var revisions = type.GetProperty("Revisions")!;

        var first = Activator.CreateInstance(type)!;
        var second = Activator.CreateInstance(type)!;

        token.GetValue(first).Should().NotBe(Guid.Empty);
        token.GetValue(second).Should().NotBe(token.GetValue(first));
        revisions.GetValue(first).Should().Be(1, "the inner initialiser's value");
    }

    [Fact]
    public void An_inner_constructor_callable_without_arguments_gives_the_defaults()
    {
        // Only a parameterless constructor used to count, so with GetWidgetQuery(int unused = 0) the defaults were not read
        // and Revisions started at 0, replacing the inner 1 whenever the caller omitted it.
        var inner = InnerSource.Replace(
            "public string ComputedOnly",
            "public GetWidgetQuery(int unused = 0) { }\n\n            public string ComputedOnly",
            StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().MatchRegex(@"public int Revisions \{ get; set; \} = __blueprintReadExposedDefaults\((true|false)\)\.Revisions;");
    }

    [Fact]
    public void When_an_inner_attribute_uses_a_constructor_the_gateway_cannot_access_then_BPGW018_is_reported()
    {
        // Only the attribute's class and argument types were checked, so a public attribute applied through an internal
        // constructor was emitted and failed with CS0122.
        var inner = InnerSource.Replace(
            "[FromHeader(\"X-Region\")]",
            "[FromHeader(\"X-Region\")]\n        [Tag(\"region\")]",
            StringComparison.Ordinal) + """

            namespace Inner
            {
                [System.AttributeUsage(System.AttributeTargets.Property)]
                public sealed class TagAttribute : System.Attribute
                {
                    internal TagAttribute(string name) { }

                    public TagAttribute() { }
                }
            }
            """;
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW018").Which.GetMessage().Should().Contain("TagAttribute");
        run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().NotContain("TagAttribute");
        run.EmitErrors.Should().NotContain(static e => e.Contains("CS0122", StringComparison.Ordinal));
    }

    [Fact]
    public void A_null_attribute_argument_keeps_the_constructor_overload_it_selected()
    {
        // A null argument used to be rendered as an untyped null, which is ambiguous between string? and Type? overloads.
        var inner = InnerSource.Replace(
            "[FromHeader(\"X-Region\")]",
            "[FromHeader(\"X-Region\")]\n        [Rule((string?)null)]",
            StringComparison.Ordinal) + """

            namespace Inner
            {
                [System.AttributeUsage(System.AttributeTargets.Property)]
                public sealed class RuleAttribute : System.Attribute
                {
                    public RuleAttribute(string? name) { }

                    public RuleAttribute(System.Type? type) { }
                }
            }
            """;
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();

        // Nor a nullable warning, which a consumer treating warnings as errors would fail on: `(string)null` used to raise CS8600.
        run.Output.GetDiagnostics().Where(static d => d.Location.SourceTree?.FilePath.EndsWith("_ExposedProperties.g.cs", StringComparison.Ordinal) == true)
            .Should().NotContain(static d => d.Severity == DiagnosticSeverity.Warning);

        var region = (IPropertySymbol)run.Output.GetTypeByMetadataName("Gateway.GetGatewayWidgetQuery")!.GetMembers("Region").Single();
        region.GetAttributes().Single(static a => a.AttributeClass!.Name == "RuleAttribute").AttributeConstructor!.Parameters.Single().Type.SpecialType
            .Should().Be(SpecialType.System_String);
    }

    [Theory]
    [InlineData("[Blueprint.Idempotency.IdempotencyKey]", false)]
    [InlineData("[Blueprint.Idempotency.IdempotencyKey(Required = true)]", true)]
    [InlineData("[Blueprint.Idempotency.IdempotencyKey(Forwarded = true, Required = true)]", true)]
    public void An_exposed_idempotency_key_is_forced_on_the_forwarder_as_on_its_inner_operation(string innerKeyAttribute, bool forced)
    {
        // The gateway is the front door its clients are generated from, so it asks for the key as the inner operation does.
        var inner = InnerSource.Replace(
            "[FromHeader(\"X-Region\")]",
            "[FromHeader(\"Idempotency-Key\")]\n        " + innerKeyAttribute,
            StringComparison.Ordinal)
            .Replace("public string? Region { get; set; }", "public Blueprint.Idempotency.IdempotencyKey? Region { get; set; }", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().Contain(forced
            ? "[global::Blueprint.Idempotency.IdempotencyKeyAttribute(Forwarded = true, Required = true)]"
            : "[global::Blueprint.Idempotency.IdempotencyKeyAttribute(Forwarded = true)]");

        var descriptor = run.Source("Gateway.GetGatewayWidgetQuery_Descriptor.g.cs");
        descriptor.Contains("this.IdempotencyKeyForced = true;", StringComparison.Ordinal).Should().Be(forced);
        descriptor.Should().NotContain("IdempotencyStoreRequired");

        // The gateway refuses a missing forced key, or an invalid one, before it forwards anything.
        run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs").Should().Contain("ValidateForwardedIdempotencyKey(context, operation.Region);");
    }

    [Fact]
    public void An_exposed_IdempotencyKey_is_copied_as_one_checked_before_forwarding_and_read_from_its_header_by_the_keys_check()
    {
        // #250: the forwarder's copy keeps the value type, so its header is answered with the idempotency 400 when it is not
        // a key, and a missing forced key is refused, before anything is forwarded.
        var inner = InnerSource
            .Replace(
                "[FromHeader(\"X-Region\")]",
                "[FromHeader(\"Idempotency-Key\")]\n        [Blueprint.Idempotency.IdempotencyKey(Required = true)]",
                StringComparison.Ordinal)
            .Replace("public string? Region { get; set; }", "public Blueprint.Idempotency.IdempotencyKey? Region { get; set; }", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs").Should().Contain("global::Blueprint.Idempotency.IdempotencyKey? Region");

        var pipeline = run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs");
        pipeline.Should().Contain("ValidateForwardedIdempotencyKey(context, operation.Region);")
            .And.Contain("operation.Region = BindIdempotencyKeyHeader(")
            .And.NotContain("idempotentRequest");
    }

    [Fact]
    public void An_exposed_idempotency_key_is_forwarded_but_the_forwarder_is_not_opted_in()
    {
        // D15 of the idempotency store (#203): the copied [IdempotencyKey] property forwards the header to the inner
        // operation, which holds the store. The forwarder itself gets no flag, no replay or record step, and none of the
        // BPP009 to BPP012 refusals and no rerun, though the key is the only thing that marks it.
        var inner = InnerSource.Replace(
            "[FromHeader(\"X-Region\")]",
            "[FromHeader(\"Idempotency-Key\")]\n        [Blueprint.Idempotency.IdempotencyKey]",
            StringComparison.Ordinal)
            .Replace("public string? Region { get; set; }", "public Blueprint.Idempotency.IdempotencyKey? Region { get; set; }", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id.StartsWith("BPP", StringComparison.Ordinal));

        var properties = run.Source("Gateway.GetGatewayWidgetQuery_ExposedProperties.g.cs");

        // Copied as Forwarded: a gateway compiled into an assembly of its own is read back from metadata, where the copy is a
        // declared member, so a plain [IdempotencyKey] there would opt the gateway in, store and rerun included, when a host builds over it.
        properties.Should().Contain("[global::Blueprint.Idempotency.IdempotencyKeyAttribute(Forwarded = true)]")
            .And.Contain("[global::Blueprint.Model.Attributes.FromHeaderAttribute(\"Idempotency-Key\")]");
        run.Source("Gateway.GetGatewayWidgetQuery_Descriptor.g.cs").Should().NotContain("IdempotencyStoreRequired");
        run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs").Should().NotContain("idempotentRequest").And.NotContain("IdempotencyRecord");
    }

    [Fact]
    public void An_exposed_idempotency_key_documents_the_inner_operations_400_and_422_on_the_forwarder()
    {
        // A consuming gateway's need: the gateway is the front door, and it passes the inner operation's 400 for a missing key and
        // 422 for a reused one back, so its own descriptor documents both, though it holds no store.
        var inner = InnerSource.Replace(
            "[FromHeader(\"X-Region\")]",
            "[FromHeader(\"Idempotency-Key\")]\n        [Blueprint.Idempotency.IdempotencyKey]",
            StringComparison.Ordinal)
            .Replace("public string? Region { get; set; }", "public Blueprint.Idempotency.IdempotencyKey? Region { get; set; }", StringComparison.Ordinal);
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(inner, "InnerContract");

        var run = RunAllGenerators([ClientSource, GatewaySource, AppSource], contract);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQuery_Descriptor.g.cs")
            .Should().Contain("new global::Blueprint.Model.OperationProblemExample(\"Invalid idempotency key\", \"idempotency_key_invalid\")")
            .And.Contain("new global::Blueprint.Model.OperationProblemExample(\"Idempotency key reused for a different request\", \"idempotency_key_reused\")")
            .And.NotContain("global::Blueprint.Runtime.", "a contract assembly may reference Blueprint.Runtime.Model alone");
    }

    [Fact]
    public void A_self_link_placeholder_binds_a_contributed_property()
    {
        var gateway = GatewaySource.Replace(
            "[RootLink(\"/gateway/widgets/{Id}\")]",
            "[SelfLink(typeof(Inner.WidgetResult), \"/gateway/widgets/{Id}\")]",
            StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, gateway, AppSource]);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQuery_Descriptor.g.cs").Should().Contain("/gateway/widgets/{Id}");
    }

    [Fact]
    public void A_GET_and_POST_exposed_operation_reads_an_unannotated_contributed_property_from_a_GETs_query_string_and_not_its_body()
    {
        // Symprex/blueprint#149's rule: a GET+POST operation's unannotated property is read from a GET's query string and
        // from any other method's body, and a GET reads no body when nothing is left there.
        var gateway = GatewaySource.Replace("[HttpGet]", "[HttpGet]\n    [HttpPost]", StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, gateway, AppSource]);

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();

        var pipeline = run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs");
        pipeline.Should().Contain("BindQueryValue(httpContext.Request.Query, \"revisions\"")
            .And.Contain("reader.ValueTextEquals(\"revisions\"u8)")
            .And.Contain("if (!global::Microsoft.AspNetCore.Http.HttpMethods.IsGet(httpContext.Request.Method))");
    }

    [Fact]
    public void When_the_gateway_disallows_expose_then_BPGW001_is_reported_at_the_attribute()
    {
        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>(
            [GatewaySource],
            new BuildPropertyOptionsProvider(("build_property.BlueprintGatewayAllowExpose", "false")),
            [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW001").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery");
        Located(diagnostic).Should().StartWith("Expose<");
    }

    [Theory]
    [InlineData("true")]
    [InlineData("")]
    public void When_the_gateway_allows_expose_or_says_nothing_then_BPGW001_is_not_reported(string value)
    {
        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>(
            [GatewaySource],
            new BuildPropertyOptionsProvider(("build_property.BlueprintGatewayAllowExpose", value)),
            [_innerContract.Value]);

        result.Diagnostics.Should().NotContain(static d => d.Id == "BPGW001");
    }

    [Fact]
    public void When_an_exposed_operation_has_only_a_non_native_authorisation_attribute_then_BPGW002_is_reported()
    {
        var gateway = GatewaySource.Replace("[AllowAnonymous]", "[Authorize]", StringComparison.Ordinal)
            + """

            namespace Gateway
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class AuthorizeAttribute : System.Attribute;
            }
            """;

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([gateway], additionalReferences: [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW002").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery");
    }

    [Theory]
    [InlineData("[MustBeAuthenticated]")]
    [InlineData("[Resource(typeof(Inner.WidgetResult))]")]
    public void When_an_exposed_operation_declares_a_native_authorisation_then_BPGW002_is_not_reported(string declaration)
    {
        var gateway = GatewaySource.Replace("[AllowAnonymous]", declaration, StringComparison.Ordinal);

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([gateway], additionalReferences: [_innerContract.Value]);

        result.Diagnostics.Should().NotContain(static d => d.Id == "BPGW002");
    }

    [Fact]
    public void When_no_client_includes_the_inner_operation_then_BPGW003_is_reported()
    {
        var run = RunAllGenerators([GatewaySource, AppSource]);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW003").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("GetWidgetQuery");
    }

    [Fact]
    public void When_two_clients_include_the_inner_operation_then_BPGW004_is_reported_naming_both()
    {
        var secondClient = ClientSource.Replace("class WidgetApi", "class OtherWidgetApi", StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, secondClient, GatewaySource, AppSource]);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW004").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("WidgetApi").And.Contain("OtherWidgetApi");
    }

    [Fact]
    public void A_referenced_clients_hand_written_method_taking_the_inner_operation_is_not_an_include()
    {
        // Clients in a referenced assembly used to be indexed by any public XAsync method whose first parameter is an
        // operation, so AuditApi's own LogAsync counted as an include and the forward reported BPGW004 beside WidgetApi.
        var referenced = InnerSource + "\n" + ClientSource + "\n" + """
            namespace Inner
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [RootLink("/pings")]
                [HttpGet]
                public partial class PingQuery : IQuery<WidgetResult>;
            }

            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.PingQuery))]
                public partial class AuditApi
                {
                    public System.Threading.Tasks.Task LogAsync(Inner.GetWidgetQuery operation) => System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """;

        var run = RunAllGenerators([GatewaySource, AppSource], CreateReferenceWithClients(referenced));

        run.GeneratorErrors.Should().BeEmpty();
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs")
            .Should().Contain("global::Blueprint.HttpClient.BlueprintClientTransport.Create<global::Gateway.WidgetApi>");
    }

    [Fact]
    public void When_an_exposed_operation_has_a_hand_written_handler_then_BPGW005_is_reported()
    {
        var handler = """
            namespace Gateway
            {
                public partial class GetGatewayWidgetQuery
                {
                    public System.Threading.Tasks.Task<Inner.WidgetResult> HandleAsync() => System.Threading.Tasks.Task.FromResult(new Inner.WidgetResult());
                }
            }
            """;

        var run = RunAllGenerators([ClientSource, GatewaySource, handler, AppSource]);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW005").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery");
    }

    [Fact]
    public void When_an_exposed_operation_declares_no_operation_interface_then_BPGW006_is_reported()
    {
        var gateway = GatewaySource.Replace(" : IQuery<Inner.WidgetResult>;", ";", StringComparison.Ordinal);

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([gateway], additionalReferences: [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW006").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("IQuery<global::Inner.WidgetResult>");
    }

    [Fact]
    public void The_generated_forward_passes_its_context_so_it_authenticates_and_translates_as_its_operation_declares()
    {
        // The context overload of ForwardAsync (#64) is what applies the caller's credential, [UpstreamCredential<T>] and
        // [TranslateError]; the context-free one applies none of them.
        var run = RunAllGenerators([ClientSource, CredentialSource, CredentialGatewaySource, AppSource]);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        run.Source("Gateway.GetGatewayWidgetQueryExecutorPipeline.g.cs").Should().Contain(
            "forwardTransport.ForwardAsync<global::Inner.GetWidgetQuery, global::Inner.WidgetResult>(context, forwardInner, null, context.OperationCancelled)");
    }

    [Fact]
    public void When_an_operation_carries_two_upstream_credential_attributes_then_BPGW015_is_reported_naming_both()
    {
        var gateway = CredentialGatewaySource.Replace(
            "[TenantToken(TenantIdProperty = nameof(Inner.GetWidgetQuery.Region))]",
            "[TenantToken(TenantIdProperty = nameof(Inner.GetWidgetQuery.Region))]\n    [UpstreamCredential<TenantTokenStrategy>]",
            StringComparison.Ordinal);

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([CredentialSource, gateway], additionalReferences: [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW015").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("TenantTokenAttribute").And.Contain("UpstreamCredentialAttribute<TenantTokenStrategy>");
    }

    [Fact]
    public void When_the_credential_type_is_not_an_upstream_credential_strategy_then_BPGW016_is_reported_at_the_attribute()
    {
        var gateway = CredentialGatewaySource.Replace(
            "[TenantToken(TenantIdProperty = nameof(Inner.GetWidgetQuery.Region))]",
            "[UpstreamCredential<NotAStrategy>]",
            StringComparison.Ordinal) + "\nnamespace Gateway { public sealed class NotAStrategy; }";

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([CredentialSource, gateway], additionalReferences: [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW016").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("NotAStrategy").And.Contain("IUpstreamCredentialStrategy");
        Located(diagnostic).Should().StartWith("UpstreamCredential<NotAStrategy>");
    }

    [Fact]
    public void When_only_the_strategy_in_another_file_changes_then_the_same_driver_reports_BPGW016_and_clears_it_when_repaired()
    {
        // The operation's descriptor plan is cached while its own declarations are unchanged; the strategy it names is not
        // one of them.
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var valid = CreateCompilation([CredentialSource, CredentialGatewaySource]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new OperationDescriptorSourceGenerator().AsSourceGenerator()], parseOptions: parseOptions);

        driver = driver.RunGenerators(valid);
        driver.GetRunResult().Diagnostics.Should().NotContain(static d => d.Id == "BPGW016");

        var strategyTree = valid.SyntaxTrees.First();
        var notAStrategy = CredentialSource.Replace("TenantTokenStrategy : IUpstreamCredentialStrategy", "TenantTokenStrategy", StringComparison.Ordinal);
        var invalid = valid.ReplaceSyntaxTree(strategyTree, CSharpSyntaxTree.ParseText(notAStrategy, (CSharpParseOptions)strategyTree.Options, strategyTree.FilePath));
        driver = driver.RunGenerators(invalid);
        driver.GetRunResult().Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW016");

        driver = driver.RunGenerators(valid);
        driver.GetRunResult().Diagnostics.Should().NotContain(static d => d.Id == "BPGW016");
    }

    [Fact]
    public void When_the_credential_type_is_an_array_then_BPGW016_is_reported_at_the_attribute()
    {
        var gateway = CredentialGatewaySource.Replace(
            "[TenantToken(TenantIdProperty = nameof(Inner.GetWidgetQuery.Region))]",
            "[UpstreamCredential<string[]>]",
            StringComparison.Ordinal);

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([CredentialSource, gateway], additionalReferences: [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW016").Which;
        diagnostic.GetMessage().Should().Contain("string[]").And.Contain("IUpstreamCredentialStrategy");
        Located(diagnostic).Should().StartWith("UpstreamCredential<string[]>");
    }

    [Fact]
    public void When_the_credential_type_is_the_strategy_interface_itself_then_BPGW016_is_not_reported()
    {
        // The runtime resolves the strategy type from the gateway's services, where the interface can be registered with
        // an implementation, so naming the interface is valid.
        var gateway = CredentialGatewaySource.Replace(
            "[TenantToken(TenantIdProperty = nameof(Inner.GetWidgetQuery.Region))]",
            "[UpstreamCredential<Blueprint.HttpClient.IUpstreamCredentialStrategy>]",
            StringComparison.Ordinal);

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([CredentialSource, gateway], additionalReferences: [_innerContract.Value]);

        result.Diagnostics.Should().NotContain(static d => d.Id == "BPGW016");
    }

    [Theory]
    [InlineData("\"NoSuchMember\"", "NoSuchMember")]
    [InlineData("nameof(NotAFactory)", "NotAFactory")]
    [InlineData("nameof(InstanceFactory)", "InstanceFactory")]
    [InlineData("nameof(SetterOnlyFactory)", "SetterOnlyFactory")]
    public void When_an_operations_TranslateError_names_no_static_ApiExceptionFactory_then_BPGW017_is_reported_at_the_attribute(string to, string name)
    {
        var gateway = CredentialGatewaySource.Replace("nameof(WidgetMissing)", to, StringComparison.Ordinal);

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([CredentialSource, gateway], additionalReferences: [_innerContract.Value]);

        var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW017").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GetGatewayWidgetQuery").And.Contain("widget_gone").And.Contain("'" + name + "'");
        Located(diagnostic).Should().StartWith("TranslateError(");
    }

    [Fact]
    public void When_a_hand_written_forwarding_operations_TranslateError_names_no_factory_then_BPGW017_is_reported()
    {
        // A hand-written ForwardAsync(context, …) reads the same attributes, so it gets the same check.
        var operation = """
            namespace Gateway
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [AllowAnonymous]
                [RootLink("/gateway/hand-written")]
                [HttpGet]
                [TranslateError("widget_gone", "Missing")]
                public partial class HandWrittenQuery : IQuery<Inner.WidgetResult>;
            }
            """;

        var result = TestHelpers.CompileOnce<OperationDescriptorSourceGenerator>([operation], additionalReferences: [_innerContract.Value]);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW017").Which.GetMessage().Should().Contain("HandWrittenQuery");
    }

    [Fact]
    public void When_the_apps_TranslateError_names_no_static_ApiExceptionFactory_then_BPGW017_is_reported_on_the_app()
    {
        var app = AppSource.Replace("[BlueprintAppScan]", "[BlueprintAppScan]\n    [Blueprint.Model.Attributes.TranslateError(\"widget_gone\", \"Missing\")]", StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, GatewaySource, app]);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW017").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("GatewayApp").And.Contain("'Missing'");
        Located(diagnostic).Should().StartWith("Blueprint.Model.Attributes.TranslateError(");
    }

    [Theory]
    [InlineData("public static Blueprint.ApiExceptionFactory? Missing = new(\"Missing\", \"missing\", 404);")]
    [InlineData("public static Blueprint.ApiExceptionFactory? Missing { get; } = new(\"Missing\", \"missing\", 404);")]
    public void A_nullable_static_ApiExceptionFactory_is_a_valid_translation_target_on_an_operation_and_an_app(string member)
    {
        // The runtime reads the factory whatever its nullable annotation, so BPGW017 must not reject one.
        var gateway = CredentialGatewaySource.Replace("nameof(WidgetMissing)", "nameof(Missing)", StringComparison.Ordinal)
            .Replace("public static readonly string NotAFactory = \"\";", member, StringComparison.Ordinal);
        var app = AppSource.Replace(
            "public partial class GatewayApp : BlueprintApp;",
            "[Blueprint.Model.Attributes.TranslateError(\"widget_gone\", nameof(Missing))]\n    public partial class GatewayApp : BlueprintApp { " + member + " }",
            StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, CredentialSource, gateway, app]);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW017");
        run.EmitErrors.Should().BeEmpty();
    }

    [Fact]
    public void When_the_credential_and_translations_are_valid_then_no_credential_or_translation_diagnostic_is_reported()
    {
        var app = AppSource.Replace(
            "public partial class GatewayApp : BlueprintApp;",
            "[Blueprint.Model.Attributes.TranslateError(\"widget_gone\", nameof(Missing))]\n    public partial class GatewayApp : BlueprintApp { public static Blueprint.ApiExceptionFactory Missing { get; } = new(\"Missing\", \"missing\", 404); }",
            StringComparison.Ordinal);

        var run = RunAllGenerators([ClientSource, CredentialSource, CredentialGatewaySource, app]);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW015" || d.Id == "BPGW016" || d.Id == "BPGW017");
        run.EmitErrors.Should().BeEmpty();
    }

    [Fact]
    public void When_an_apps_translation_target_becomes_invalid_then_the_same_driver_reports_BPGW017_and_clears_it_when_repaired()
    {
        // The app's operation scan is cached while its attributed declaration is unchanged; its translation check must not
        // be, since the factory can be declared in another part of the class.
        var app = AppSource.Replace(
            "public partial class GatewayApp : BlueprintApp;",
            "[Blueprint.Model.Attributes.TranslateError(\"widget_gone\", nameof(Missing))]\n    public partial class GatewayApp : BlueprintApp;",
            StringComparison.Ordinal);
        static string Factory(string factoryType) =>
            "namespace Gateway { public partial class GatewayApp { public static " + factoryType + " Missing { get; } = default!; } }";

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var valid = CreateCompilation([ClientSource, GatewaySource, app, Factory("Blueprint.ApiExceptionFactory")]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new AppDataModelSourceGenerator().AsSourceGenerator()], parseOptions: parseOptions);

        driver = driver.RunGenerators(valid);
        driver.GetRunResult().Diagnostics.Should().NotContain(static d => d.Id == "BPGW017");

        var factoryTree = valid.SyntaxTrees.Last();
        var invalid = valid.ReplaceSyntaxTree(factoryTree, CSharpSyntaxTree.ParseText(Factory("string"), (CSharpParseOptions)factoryTree.Options, factoryTree.FilePath));
        driver = driver.RunGenerators(invalid);
        driver.GetRunResult().Diagnostics.Should().ContainSingle(static d => d.Id == "BPGW017");

        driver = driver.RunGenerators(valid);
        driver.GetRunResult().Diagnostics.Should().NotContain(static d => d.Id == "BPGW017");
    }

    /// <summary>
    /// Adds an internal validation attribute to the inner operation's <c>Revisions</c>, visible to the gateway's assembly or not.
    /// </summary>
    private static string WithInternalValidation(string innerSource, bool visibleToGateway)
    {
        var attribute = """
            namespace Inner
            {
                internal sealed class EvenAttribute : System.ComponentModel.DataAnnotations.ValidationAttribute
                {
                    public override bool IsValid(object? value) => value is int i && i % 2 == 0;
                }
            }
            """;

        var source = innerSource.Replace("[Range(1, 10)]", "[Range(1, 10)]\n        [Even]", StringComparison.Ordinal) + "\n" + attribute;
        return visibleToGateway ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Gateway\")]\n" + source : source;
    }

    internal static string Located(Diagnostic diagnostic)
    {
        var tree = diagnostic.Location.SourceTree!;
        return tree.GetText().ToString(diagnostic.Location.SourceSpan);
    }

    private static string Updated(MultiGeneratorEditResult result, string hintName)
    {
        return result.Updated.GetGeneratedSources(nameof(OperationDescriptorSourceGenerator))
            .Single(s => s.HintName == hintName).SourceText;
    }

    internal static AllGeneratorsRun RunAllGenerators(string[] sources, MetadataReference? innerContract = null, params MetadataReference[] additionalReferences)
    {
        var generators = new IIncrementalGenerator[]
        {
            new OperationDescriptorSourceGenerator(),
            new OperationExecutorPipelineSourceGenerator(),
            new AppDataModelSourceGenerator(),
            new TypedClientGenerator(),
        };
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CreateCompilation(sources, innerContract, additionalReferences);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators.Select(static g => g.AsSourceGenerator()),
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var first = driver.GetRunResult();
        first.Results.Should().OnlyContain(static r => r.Exception == null);

        var emitErrors = output.Emit(new MemoryStream()).Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.ToString())
            .ToList();

        // The descriptor and app generators replay from cache. The pipeline generator re-renders on every compilation, as
        // it always has (its tests opt out with assertCacheability: false).
        var second = driver.RunGenerators(compilation.Clone()).GetRunResult();
        var cached = new[] { 0, 2 }.All(index => second.Results[index].TrackedOutputSteps
            .SelectMany(static s => s.Value)
            .SelectMany(static s => s.Outputs)
            .All(static o => o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged));

        return new AllGeneratorsRun(
            first.Diagnostics,
            emitErrors,
            first.GeneratedTrees.ToDictionary(static t => Path.GetFileName(t.FilePath), static t => t.ToString(), StringComparer.Ordinal),
            cached,
            output);
    }

    /// <summary>
    /// Compiles an inner contract with what the descriptor generator emits for it, and returns its image, for a test that
    /// loads it to run the gateway's code.
    /// </summary>
    private static byte[] EmitWithDescriptors(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "InnerContract",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            TestHelpers.CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver.Create([new OperationDescriptorSourceGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _);

        using var stream = new MemoryStream();
        var emit = generated.Emit(stream);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)));
        return stream.ToArray();
    }

    /// <summary>
    /// Builds a referenced assembly as a consumer's is built, with its operations' request builders and its typed clients'
    /// generated halves, which another assembly's generators see only as metadata.
    /// </summary>
    private static MetadataReference CreateReferenceWithClients(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "InnerContract",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            TestHelpers.CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver.Create(
                [new OperationDescriptorSourceGenerator().AsSourceGenerator(), new TypedClientGenerator().AsSourceGenerator()],
                parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty(string.Join(Environment.NewLine, diagnostics));

        using var stream = new MemoryStream();
        var emit = generated.Emit(stream);
        emit.Success.Should().BeTrue(string.Join(Environment.NewLine, emit.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)));

        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    internal static CSharpCompilation CreateCompilation(string[] sources, MetadataReference? innerContract = null, params MetadataReference[] additionalReferences)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Diagnose);
        var references = TestHelpers.CreateMetadataReferences().Append(innerContract ?? _innerContract.Value).Concat(additionalReferences);

        return CSharpCompilation.Create(
            "Gateway",
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, parseOptions, s.Contains("[Expose<", StringComparison.Ordinal) ? "Gateway.cs" : $"Input{i}.cs")),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    /// <summary>
    /// Loads in-memory assemblies by name, and everything else as the test itself has it.
    /// </summary>
    private sealed class InMemoryLoadContext(params (string Name, byte[] Image)[] images)
        : System.Runtime.Loader.AssemblyLoadContext(isCollectible: true)
    {
        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName assemblyName)
        {
            foreach (var (name, image) in images)
            {
                if (name == assemblyName.Name)
                {
                    return this.LoadFromStream(new MemoryStream(image));
                }
            }

            return null;
        }
    }

    internal sealed record AllGeneratorsRun(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        IReadOnlyList<string> EmitErrors,
        IReadOnlyDictionary<string, string> Sources,
        bool DescriptorAndAppReplayedFromCache,
        Compilation Output)
    {
        // BP007 asks the app for a serializer context, which the STJ generator would complete; it does not run here.
        public IEnumerable<Diagnostic> GeneratorErrors => this.GeneratorDiagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error && d.Id != "BP007");

        public string Source(string hintName)
        {
            return this.Sources.TryGetValue(hintName, out var source)
                ? source
                : throw new InvalidOperationException($"No generated source '{hintName}'; generated: {string.Join(", ", this.Sources.Keys)}");
        }
    }

    private sealed class BuildPropertyOptionsProvider(params (string Key, string Value)[] globals)
        : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
    {
        private readonly Options _global = new(globals.ToDictionary(static g => g.Key, static g => g.Value, StringComparer.Ordinal));

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions => this._global;

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            return Options.Empty;
        }

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            return Options.Empty;
        }

        private sealed class Options(Dictionary<string, string> values) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions
        {
            public static readonly Options Empty = new([]);

            public override bool TryGetValue(string key, out string value)
            {
                return values.TryGetValue(key, out value!);
            }
        }
    }
}
