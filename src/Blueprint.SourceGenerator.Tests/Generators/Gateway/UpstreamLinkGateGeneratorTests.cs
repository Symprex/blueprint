using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Blueprint.SourceGenerator.Generators.Pipelines;
using Blueprint.SourceGenerator.Modules.Gateway;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Tests.Generators.Gateway;

/// <summary>
/// The upstream link gate (D4, D8, D11, D12): the descriptor of an operation marked <c>[Expose&lt;TInner&gt;]</c> or
/// <c>[ForwardsTo&lt;TInner&gt;]</c> names the <c>[BlueprintClient]</c> that includes <c>TInner</c> and, for each resource
/// type <c>TInner</c> links to, the rels <c>TInner</c>'s own links write on it, so the runtime can hide a gateway link the
/// inner service hid.
/// </summary>
public class UpstreamLinkGateGeneratorTests
{
    private const string InnerSource = """
        namespace Inner
        {
            using Blueprint;
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            public class WidgetResult : ApiResource
            {
                public string Id { get; set; } = "";
            }

            public class OtherResult : ApiResource
            {
                public string Id { get; set; } = "";
            }

            [Link(typeof(WidgetResult), "/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveWidgetCommand : ICommand<WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            [Link(typeof(WidgetResult), "/widgets/{Id}/restore")]
            [HttpPost]
            public partial class RestoreWidgetCommand : ICommand<WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            [SelfLink(typeof(WidgetResult), "/widgets/{Id}")]
            [Link(typeof(WidgetResult), "/widgets/{Id}/again", Rel = "again")]
            [Link(typeof(OtherResult), "/others/{Id}/touch", Rel = "touch")]
            [HttpGet]
            public partial class GetWidgetQuery : IQuery<WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            [UnexposedOperation]
            [Link(typeof(WidgetResult), "/widgets/{Id}/hide", Rel = "hide")]
            [HttpPost]
            public partial class HideWidgetCommand : ICommand<WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            [HttpGet]
            [RootLink("/widgets/{Id}/plain")]
            public partial class PlainWidgetQuery : IQuery<WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            [Link(typeof(WidgetResult), "/widgets/{Id}/unlisted", Rel = "unlisted")]
            [HttpPost]
            public partial class UnlistedWidgetCommand : ICommand<WidgetResult>
            {
                public string Id { get; set; } = "";
            }
        }
        """;

    private const string ClientSource = """
        namespace Gateway
        {
            using Blueprint.HttpClient;

            [BlueprintClient]
            [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
            [BlueprintClientInclude(typeof(Inner.RestoreWidgetCommand))]
            [BlueprintClientInclude(typeof(Inner.GetWidgetQuery))]
            [BlueprintClientInclude(typeof(Inner.PlainWidgetQuery))]
            [BlueprintClientInclude(typeof(Inner.HideWidgetCommand))]
            public partial class WidgetApi;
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

    /// <summary>
    /// A resource type of the gateway's own, which no inner operation links.
    /// </summary>
    private const string MappedWidget = """
        public class MappedWidget : ApiResource
        {
            public string Id { get; set; } = "";
        }

        """;

    private const string LinkedExposedOperation = """
        [Expose<Inner.ArchiveWidgetCommand>]
        [AllowAnonymous]
        [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
        [HttpPost]
        public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
        """;

    private static readonly Lazy<MetadataReference> _innerContract = new(
        static () => TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(InnerSource, "InnerContract"));

    [Fact]
    public void An_exposed_operation_gates_on_the_explicit_rel_of_the_inner_operations_link()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW036");
        Gate(run, "ArchiveGatewayWidgetCommand").Should().Contain("typeof(global::Gateway.WidgetApi)")
            .And.Contain("[typeof(global::Inner.WidgetResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"archive\")");
        run.DescriptorAndAppReplayedFromCache.Should().BeTrue();
    }

    [Fact]
    public void An_exposed_operation_gates_on_the_default_rel_of_an_inner_link_that_names_none()
    {
        // The default rel is the descriptor name, the operation's name without its Command suffix.
        var run = Run("""
            [Expose<Inner.RestoreWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/restore")]
            [HttpPost]
            public partial class RestoreGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        Gate(run, "RestoreGatewayWidgetCommand").Should().Contain("[typeof(global::Inner.WidgetResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"RestoreWidget\")");
    }

    [Fact]
    public void A_forwarded_operation_gates_on_every_rel_the_inner_operation_writes_on_each_resource_type()
    {
        // [SelfLink] defaults to "self"; two links to one resource type give two rels, any of which counts.
        var run = Run("""
            [ForwardsTo<Inner.GetWidgetQuery>]
            [AllowAnonymous]
            [HttpGet]
            [RootLink("/gateway/widgets/{Id}")]
            [SelfLink(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}")]
            [Link(typeof(Inner.OtherResult), "/gateway/others/{Id}/touch", Rel = "touch")]
            public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>
            {
                public string Id { get; set; } = "";
            }
            """);

        run.EmitErrors.Should().BeEmpty();
        Gate(run, "GetGatewayWidgetQuery").Should().Contain("[typeof(global::Inner.WidgetResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"again\", \"self\")")
            .And.Contain("[typeof(global::Inner.OtherResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"touch\")");
    }

    [Fact]
    public void An_exposed_operation_whose_inner_operation_links_to_no_resource_has_no_gate()
    {
        var run = Run("""
            [Expose<Inner.PlainWidgetQuery>]
            [AllowAnonymous]
            [HttpGet]
            [RootLink("/gateway/widgets/{Id}/plain")]
            public partial class PlainGatewayWidgetQuery : IQuery<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.PlainGatewayWidgetQuery_Descriptor.g.cs").Should().NotContain("UpstreamLinkGate");
    }

    [Fact]
    public async Task The_gate_of_an_exposed_operation_matches_the_snapshot()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        await Verify(Gate(run, "ArchiveGatewayWidgetCommand")).UseDirectory("Snapshots");
    }

    [Fact]
    public void A_gateway_link_to_a_resource_the_inner_operation_does_not_link_is_reported_by_BPGW036()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [Link(typeof(Inner.OtherResult), "/gateway/others/{Id}/archive", Rel = "archive-other")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW036").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("ArchiveGatewayWidgetCommand").And.Contain("OtherResult").And.Contain("ArchiveWidgetCommand")
            .And.Contain("IgnoreUpstreamLinks");
    }

    [Fact]
    public void A_gateway_self_link_the_inner_operation_does_not_write_is_reported_by_BPGW036()
    {
        // ArchiveWidgetCommand links to WidgetResult but never as a self link of the one the gateway's self link names.
        var run = Run("""
            [Expose<Inner.PlainWidgetQuery>]
            [AllowAnonymous]
            [SelfLink(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}")]
            [HttpGet]
            public partial class PlainGatewayWidgetQuery : IQuery<Inner.WidgetResult>;
            """);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW036")
            .Which.GetMessage().Should().Contain("PlainGatewayWidgetQuery").And.Contain("WidgetResult");
    }

    [Fact]
    public void An_unexposed_inner_operation_does_not_gate_and_is_reported_by_BPGW036()
    {
        var run = Run("""
            [Expose<Inner.HideWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/hide", Rel = "hide")]
            [HttpPost]
            public partial class HideGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.HideGatewayWidgetCommand_Descriptor.g.cs").Should().NotContain("UpstreamLinkGate");
        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW036").Which;
        diagnostic.GetMessage().Should().Contain("HideGatewayWidgetCommand").And.Contain("UnexposedOperation").And.Contain("HideWidgetCommand");
    }

    [Fact]
    public void A_gateway_link_the_inner_operation_writes_on_the_resource_is_not_reported()
    {
        var run = Run("""
            [Expose<Inner.GetWidgetQuery>]
            [AllowAnonymous]
            [SelfLink(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}")]
            [Link(typeof(Inner.OtherResult), "/gateway/others/{Id}/touch", Rel = "touch")]
            [HttpGet]
            public partial class SelfGatewayWidgetQuery : IQuery<Inner.WidgetResult>;
            """);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW036");
    }

    [Fact]
    public void An_operation_that_ignores_upstream_links_has_no_gate()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [IgnoreUpstreamLinks]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        run.Source("Gateway.ArchiveGatewayWidgetCommand_Descriptor.g.cs").Should().NotContain("UpstreamLinkGate");
    }

    [Fact]
    public void An_operation_that_ignores_upstream_links_is_not_reported_by_BPGW036()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [IgnoreUpstreamLinks]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [Link(typeof(Inner.OtherResult), "/gateway/others/{Id}/archive", Rel = "archive-other")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW036");
    }

    [Fact]
    public void A_hand_written_operation_with_upstream_links_gates_on_the_inner_operations_rels()
    {
        var run = Run("""
            [UpstreamLinks<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive-here")]
            [HttpPost]
            public partial class ArchiveHandWrittenWidgetCommand : ICommand<Inner.WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            public class ArchiveHandWrittenWidgetCommandHandler
            {
                public Inner.WidgetResult Handle(ArchiveHandWrittenWidgetCommand command) => new Inner.WidgetResult();
            }
            """);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW036" || d.Id == "BPGW037");

        // The inner operation's rel, not the gateway link's own.
        Gate(run, "ArchiveHandWrittenWidgetCommand").Should().Contain("typeof(global::Gateway.WidgetApi)")
            .And.Contain("[typeof(global::Inner.WidgetResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"archive\")");
        run.DescriptorAndAppReplayedFromCache.Should().BeTrue();
    }

    [Fact]
    public void An_explicit_rel_gates_a_hand_written_operations_link_to_a_type_of_the_gateways_own_on_that_rel()
    {
        var run = Run(MappedWidget + """
            [UpstreamLinks<Inner.ArchiveWidgetCommand>(Rel = "archive")]
            [AllowAnonymous]
            [Link(typeof(MappedWidget), "/gateway/mapped-widgets/{Id}/archive", Rel = "archive-mapped")]
            [HttpPost]
            public partial class ArchiveMappedWidgetCommand : ICommand<MappedWidget>
            {
                public string Id { get; set; } = "";
            }

            public class ArchiveMappedWidgetCommandHandler
            {
                public MappedWidget Handle(ArchiveMappedWidgetCommand command) => new MappedWidget();
            }
            """);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW036" || d.Id == "BPGW037");

        // Gated for each type the operation links, and only those: the inner operation's own WidgetResult rel is not asked.
        Gate(run, "ArchiveMappedWidgetCommand").Should().Contain("typeof(global::Gateway.WidgetApi)")
            .And.Contain("[typeof(global::Gateway.MappedWidget)] = global::System.Collections.Immutable.ImmutableArray.Create(\"archive\")")
            .And.NotContain("Inner.WidgetResult");
        run.DescriptorAndAppReplayedFromCache.Should().BeTrue();
    }

    [Fact]
    public void A_hand_written_operations_link_to_a_type_the_inner_operation_does_not_link_is_reported_by_BPGW036_when_no_rel_is_named()
    {
        var run = Run(MappedWidget + """
            [UpstreamLinks<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(MappedWidget), "/gateway/mapped-widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveMappedWidgetCommand : ICommand<MappedWidget>
            {
                public string Id { get; set; } = "";
            }

            public class ArchiveMappedWidgetCommandHandler
            {
                public MappedWidget Handle(ArchiveMappedWidgetCommand command) => new MappedWidget();
            }
            """);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW036")
            .Which.GetMessage().Should().Contain("ArchiveMappedWidgetCommand").And.Contain("MappedWidget").And.Contain("ArchiveWidgetCommand");
        run.Source("Gateway.ArchiveMappedWidgetCommand_Descriptor.g.cs").Should().NotContain("Gateway.MappedWidget)] =");
    }

    [Fact]
    public void An_explicit_rel_on_an_exposed_operation_naming_its_own_inner_operation_wins_over_the_inner_operations_rels()
    {
        // GetWidgetQuery writes "again" and "self" on WidgetResult, and "touch" on OtherResult.
        var run = Run("""
            [Expose<Inner.GetWidgetQuery>]
            [UpstreamLinks<Inner.GetWidgetQuery>(Rel = "again")]
            [AllowAnonymous]
            [SelfLink(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}")]
            [HttpGet]
            public partial class GetGatewayWidgetQuery : IQuery<Inner.WidgetResult>;
            """);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        Gate(run, "GetGatewayWidgetQuery").Should().Contain("[typeof(global::Inner.WidgetResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"again\")")
            .And.NotContain("Inner.OtherResult");
    }

    [Theory]
    [InlineData("""
        [Expose<Inner.ArchiveWidgetCommand>]
        [UpstreamLinks<Inner.RestoreWidgetCommand>(Rel = "restore")]
        [AllowAnonymous]
        [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
        [HttpPost]
        public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
        """)]
    [InlineData("""
        [ForwardsTo<Inner.ArchiveWidgetCommand>]
        [UpstreamLinks<Inner.RestoreWidgetCommand>(Rel = "restore")]
        [AllowAnonymous]
        [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
        [HttpPost]
        public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>
        {
            public string Id { get; set; } = "";
        }
        """)]
    public void Upstream_links_naming_another_operation_than_the_one_an_operation_forwards_to_is_reported_by_BPGW037(string operation)
    {
        var run = Run(operation);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW037").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("ArchiveGatewayWidgetCommand").And.Contain("RestoreWidgetCommand").And.Contain("ArchiveWidgetCommand");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).Should().StartWith("UpstreamLinks<");
    }

    [Fact]
    public void Upstream_links_naming_the_operation_it_forwards_to_without_a_rel_is_not_reported()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [UpstreamLinks<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW037");
        Gate(run, "ArchiveGatewayWidgetCommand").Should().Contain("[typeof(global::Inner.WidgetResult)] = global::System.Collections.Immutable.ImmutableArray.Create(\"archive\")");
    }

    [Fact]
    public void A_hand_written_operations_upstream_links_to_an_operation_no_client_includes_is_reported_by_BPGW037()
    {
        var run = Run(HandWrittenArchive("Inner.UnlistedWidgetCommand"));

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW037").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("ArchiveHandWrittenWidgetCommand").And.Contain("UnlistedWidgetCommand").And.Contain("BlueprintClientInclude");
    }

    [Fact]
    public void A_hand_written_operations_upstream_links_to_an_operation_several_clients_include_is_reported_by_BPGW037()
    {
        const string SecondClient = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class SecondWidgetApi;
            }
            """;

        var run = Run(HandWrittenArchive("Inner.ArchiveWidgetCommand"), SecondClient);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW037").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("ArchiveWidgetCommand").And.Contain("Gateway.WidgetApi").And.Contain("Gateway.SecondWidgetApi");
    }

    [Fact]
    public void A_hand_written_operations_upstream_links_to_an_unexposed_operation_does_not_gate_even_with_a_rel_and_is_reported_by_BPGW036()
    {
        var run = Run("""
            [UpstreamLinks<Inner.HideWidgetCommand>(Rel = "hide")]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/hide", Rel = "hide")]
            [HttpPost]
            public partial class HideHandWrittenWidgetCommand : ICommand<Inner.WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            public class HideHandWrittenWidgetCommandHandler
            {
                public Inner.WidgetResult Handle(HideHandWrittenWidgetCommand command) => new Inner.WidgetResult();
            }
            """);

        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.HideHandWrittenWidgetCommand_Descriptor.g.cs").Should().NotContain("UpstreamLinkGate");
        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW036")
            .Which.GetMessage().Should().Contain("HideHandWrittenWidgetCommand").And.Contain("UnexposedOperation");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_rel_on_upstream_links_is_reported_by_BPGW037_and_gates_nothing(string rel)
    {
        // No upstream writes a link under a blank rel, so a gate on one would hide the link on every resource it reads.
        var run = Run($$"""
            [UpstreamLinks<Inner.ArchiveWidgetCommand>(Rel = "{{rel}}")]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveHandWrittenWidgetCommand : ICommand<Inner.WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            public class ArchiveHandWrittenWidgetCommandHandler
            {
                public Inner.WidgetResult Handle(ArchiveHandWrittenWidgetCommand command) => new Inner.WidgetResult();
            }
            """);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW037").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("ArchiveHandWrittenWidgetCommand").And.Contain("Rel").And.Contain("blank").And.Contain($"\"{rel}\"");
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan).Should().StartWith("UpstreamLinks<");
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW036", "the error says why the link is not gated");

        // The error stops the descriptor being emitted, so the gate is asked for directly.
        var operation = run.Output.GetTypeByMetadataName("Gateway.ArchiveHandWrittenWidgetCommand")!;
        UpstreamLinkGate.Resolve(operation, () => GatewayForward.GetClientIndex(run.Output)).Should().BeNull();
    }

    [Fact]
    public void A_blank_rel_on_upstream_links_naming_the_operation_it_forwards_to_is_reported_by_BPGW037()
    {
        var run = Run("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [UpstreamLinks<Inner.ArchiveWidgetCommand>(Rel = "")]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW037")
            .Which.GetMessage().Should().Contain("ArchiveGatewayWidgetCommand").And.Contain("blank");
        UpstreamLinkGate.Resolve(run.Output.GetTypeByMetadataName("Gateway.ArchiveGatewayWidgetCommand")!, () => GatewayForward.GetClientIndex(run.Output))
            .Should().BeNull();
    }

    [Fact]
    public void Ignore_upstream_links_beats_upstream_links_on_a_hand_written_operation()
    {
        var run = Run("[IgnoreUpstreamLinks]\n" + HandWrittenArchive("Inner.ArchiveWidgetCommand"));

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorErrors.Should().BeEmpty();
        run.Source("Gateway.ArchiveHandWrittenWidgetCommand_Descriptor.g.cs").Should().NotContain("UpstreamLinkGate");
    }

    [Fact]
    public void Ignore_upstream_links_on_a_hand_written_operation_silences_BPGW037_for_an_inner_operation_no_client_includes()
    {
        var run = Run("[IgnoreUpstreamLinks]\n" + HandWrittenArchive("Inner.UnlistedWidgetCommand"));

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW037" || d.Id == "BPGW036");
        run.EmitErrors.Should().BeEmpty();
        run.Source("Gateway.ArchiveHandWrittenWidgetCommand_Descriptor.g.cs").Should().NotContain("UpstreamLinkGate");
    }

    /// <summary>
    /// A compilation of the gateway operation alone against the inner contract, as a contract assembly that no client is visible to.
    /// </summary>
    private static ExposeGeneratorTests.AllGeneratorsRun RunWithoutClient(string gatewayOperation)
    {
        var gateway = "namespace Gateway\n{\n    using Blueprint.Model;\n    using Blueprint.Model.Attributes;\n\n" + gatewayOperation + "\n}";

        return ExposeGeneratorTests.RunAllGenerators([gateway], _innerContract.Value);
    }

    [Fact]
    public void A_linked_exposed_operation_no_client_is_visible_to_is_reported_by_BPGW038()
    {
        var run = RunWithoutClient(LinkedExposedOperation);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW038").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("ArchiveGatewayWidgetCommand").And.Contain("ArchiveWidgetCommand").And.Contain("IgnoreUpstreamLinks");
    }

    [Fact]
    public void A_forwarding_operation_that_ignores_upstream_links_is_not_reported_by_BPGW038()
    {
        var run = RunWithoutClient("[IgnoreUpstreamLinks]\n" + LinkedExposedOperation);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW038");
    }

    [Fact]
    public void A_forwarding_operation_with_no_links_is_not_reported_by_BPGW038()
    {
        var run = RunWithoutClient("""
            [Expose<Inner.ArchiveWidgetCommand>]
            [AllowAnonymous]
            [HttpPost]
            public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW038");
    }

    [Fact]
    public void A_forwarding_operation_to_an_unexposed_inner_operation_is_not_reported_by_BPGW038()
    {
        var run = RunWithoutClient("""
            [Expose<Inner.HideWidgetCommand>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/hide", Rel = "hide")]
            [HttpPost]
            public partial class HideGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            """);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW038");
    }

    [Fact]
    public void A_forwarding_operation_whose_client_is_visible_is_not_reported_by_BPGW038()
    {
        var run = Run(LinkedExposedOperation);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW038");
    }

    [Fact]
    public void A_hand_written_operation_no_client_is_visible_to_is_reported_by_BPGW037_alone()
    {
        var run = RunWithoutClient(HandWrittenArchive("Inner.ArchiveWidgetCommand"));

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW037");
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW038");
    }

    [Fact]
    public void An_inner_operation_several_clients_include_is_not_reported_by_BPGW038_and_gates_nothing()
    {
        const string SecondClient = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class SecondWidgetApi;
            }
            """;

        var run = Run(LinkedExposedOperation, SecondClient);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW038");
        UpstreamLinkGate.Resolve(run.Output.GetTypeByMetadataName("Gateway.ArchiveGatewayWidgetCommand")!, () => GatewayForward.GetClientIndex(run.Output))
            .Should().BeNull("whose reads vouch for the link is ambiguous");
    }

    [Fact]
    public void The_cache_key_tells_no_visible_client_from_several()
    {
        // Neither resolves a gate, so only the BPGW038 input tells them apart.
        const string TwoClients = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class FirstApi;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class SecondApi;
            }
            """;

        var gateway = "namespace Gateway\n{\n    using Blueprint.Model;\n    using Blueprint.Model.Attributes;\n\n" + LinkedExposedOperation + "\n}";
        var without = ExposeGeneratorTests.RunAllGenerators([gateway], _innerContract.Value);
        var with = ExposeGeneratorTests.RunAllGenerators([TwoClients, gateway], _innerContract.Value);

        OperationDescriptorSourceGenerator.GetUpstreamLinkGateKey(without.Output.GetTypeByMetadataName("Gateway.ArchiveGatewayWidgetCommand")!, without.Output)
            .Should().NotBe(OperationDescriptorSourceGenerator.GetUpstreamLinkGateKey(with.Output.GetTypeByMetadataName("Gateway.ArchiveGatewayWidgetCommand")!, with.Output));
    }

    [Fact]
    public void A_resource_type_only_the_inner_operation_links_is_not_named_by_the_gate_even_when_it_is_inaccessible()
    {
        // The gate used to name every type the inner operation links, so an internal one in the referenced contract
        // rendered as typeof(...) in the gateway, which cannot name it (CS0122).
        const string InternalInner = """
            namespace Inner
            {
                using Blueprint;
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                public class WidgetResult : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                internal class InternalResource : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                [Link(typeof(WidgetResult), "/widgets/{Id}/archive", Rel = "archive")]
                [Link(typeof(InternalResource), "/internal/{Id}/touch", Rel = "touch")]
                [HttpPost]
                public partial class ArchiveWidgetCommand : ICommand<WidgetResult>
                {
                    public string Id { get; set; } = "";
                }
            }
            """;

        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(InternalInner, "InnerContract");
        var gateway = """
            namespace Gateway
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [Expose<Inner.ArchiveWidgetCommand>]
                [AllowAnonymous]
                [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
                [HttpPost]
                public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            }
            """;

        const string Client = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class WidgetApi;
            }
            """;

        var run = ExposeGeneratorTests.RunAllGenerators([Client, gateway, AppSource], contract);

        run.EmitErrors.Should().BeEmpty();
        Gate(run, "ArchiveGatewayWidgetCommand").Should().Contain("[typeof(global::Inner.WidgetResult)]")
            .And.NotContain("InternalResource");
    }

    [Fact]
    public void The_cache_key_tells_apart_rels_that_a_comma_would_join_alike()
    {
        // ["archive", "restore"] and ["archive,restore"] used to join to the same comma-separated fingerprint.
        var apart = GateKey(WithInnerLinks("""
            [Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]
            [Link(typeof(WidgetResult), "/widgets/{Id}/b", Rel = "restore")]
            """));
        var joined = GateKey(WithInnerLinks("""
            [Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive,restore")]
            """));

        apart.Should().NotBeEmpty();
        joined.Should().NotBeEmpty();
        joined.Should().NotBe(apart);
    }

    [Fact]
    public void A_rel_another_operation_of_the_inner_service_writes_on_the_same_resource_is_reported_by_BPGW039_and_still_gates()
    {
        // An inner app registers one link per rel and resource type, so the "archive" it writes may be the other operation's.
        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""", PurgeWidget("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "archive")]""")),
            LinkedExposedOperation);

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW039").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("ArchiveGatewayWidgetCommand").And.Contain("ArchiveWidgetCommand").And.Contain("PurgeWidgetCommand").And.Contain("archive").And.Contain("WidgetResult");
        Gate(run, "ArchiveGatewayWidgetCommand").Should().Contain("\"archive\"", "a gate can only hide a link, so dropping it would show more");
    }

    [Fact]
    public void A_self_rel_two_inner_operations_share_is_reported_by_BPGW039()
    {
        var run = RunAgainst(
            WithInnerLinks("""[SelfLink(typeof(WidgetResult), "/widgets/{Id}")]""", PurgeWidget("""[SelfLink(typeof(WidgetResult), "/widgets/by-name/{Id}")]""")),
            LinkedExposedOperation);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW039")
            .Which.GetMessage().Should().Contain("PurgeWidgetCommand").And.Contain("self");
    }

    [Fact]
    public void An_explicit_rel_another_inner_operation_shares_is_reported_by_BPGW039()
    {
        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""", PurgeWidget("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "archive")]""")),
            """[UpstreamLinks<Inner.ArchiveWidgetCommand>(Rel = "archive")]""" + "\n" + LinkedExposedOperation);

        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW039");
    }

    [Theory]
    [InlineData("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "purge")]""", "")]
    [InlineData("""[Link(typeof(OtherResult), "/others/{Id}/purge", Rel = "archive")]""", "")]
    [InlineData("""[UnexposedOperation, Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "archive")]""", "")]
    [InlineData("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "archive")]""", "[IgnoreUpstreamLinks]\n")]
    public void A_rel_only_the_inner_operation_writes_or_that_gates_nothing_is_not_reported_by_BPGW039(string otherLink, string optOut)
    {
        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""", PurgeWidget(otherLink)),
            optOut + LinkedExposedOperation);

        run.EmitErrors.Should().BeEmpty();
        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW039");
    }

    [Fact]
    public void A_rel_an_operation_only_another_client_of_the_same_contract_includes_writes_is_reported_by_BPGW039()
    {
        const string OtherClient = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.PurgeWidgetCommand))]
                public partial class OtherApi;
            }
            """;

        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""", PurgeWidget("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "archive")]""")),
            LinkedExposedOperation,
            OtherClient);

        // One contract assembly is one service, whichever client includes the operation, so it may be the one whose link was
        // written. BPGW040 tells services apart the same way, and says nothing here.
        run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW039")
            .Which.GetMessage().Should().Contain("PurgeWidgetCommand");
    }

    [Fact]
    public void A_gated_type_another_clients_service_links_too_is_reported_by_BPGW040_and_still_gates()
    {
        // A resource says which links it was read with, not which service wrote them: a widget the other service answered
        // would be judged on whether that service wrote "archive".
        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]"""),
            LinkedExposedOperation,
            OtherService("""[Link(typeof(Inner.WidgetResult), "/elsewhere/{Id}", Rel = "find")]"""));

        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle(static d => d.Id == "BPGW040").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("ArchiveGatewayWidgetCommand").And.Contain("WidgetResult").And.Contain("WidgetApi").And.Contain("OtherApi").And.Contain("FindWidgetCommand");
        diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().StartWith("Link(typeof(Inner.WidgetResult)", "one link can be silenced with a #pragma");
        Gate(run, "ArchiveGatewayWidgetCommand").Should().Contain("\"archive\"");
    }

    [Theory]
    [InlineData("""[Link(typeof(Inner.OtherResult), "/elsewhere/{Id}", Rel = "find")]""", "")]
    [InlineData("""[UnexposedOperation, Link(typeof(Inner.WidgetResult), "/elsewhere/{Id}", Rel = "find")]""", "")]
    [InlineData("""[Link(typeof(Inner.WidgetResult), "/elsewhere/{Id}", Rel = "find")]""", "[IgnoreUpstreamLinks]\n")]
    public void A_type_the_other_service_does_not_link_or_that_gates_nothing_is_not_reported_by_BPGW040(string otherLink, string optOut)
    {
        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]"""),
            optOut + LinkedExposedOperation,
            OtherService(otherLink));

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW040");
    }

    [Fact]
    public void A_type_linked_through_two_clients_of_one_contract_assembly_is_not_reported_by_BPGW040()
    {
        // One service's operations, split between two clients: whichever read the widget, the same service wrote its links.
        const string SecondClient = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.PurgeWidgetCommand))]
                public partial class OtherApi;
            }
            """;

        var run = RunAgainst(
            WithInnerLinks("""[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""", PurgeWidget("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "purge")]""")),
            LinkedExposedOperation,
            SecondClient);

        run.GeneratorDiagnostics.Should().NotContain(static d => d.Id == "BPGW040");
    }

    [Fact]
    public void The_cache_key_changes_when_another_clients_service_links_the_gated_type()
    {
        const string Links = """[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""";

        GateKey(WithInnerLinks(Links), OtherService("""[Link(typeof(Inner.WidgetResult), "/elsewhere/{Id}", Rel = "find")]"""))
            .Should().NotBe(GateKey(WithInnerLinks(Links), OtherService(string.Empty)));
    }

    [Fact]
    public void The_cache_key_changes_when_another_inner_operation_takes_the_rel()
    {
        const string Links = """[Link(typeof(WidgetResult), "/widgets/{Id}/a", Rel = "archive")]""";

        var shared = GateKey(WithInnerLinks(Links, PurgeWidget("""[Link(typeof(WidgetResult), "/widgets/{Id}/purge", Rel = "archive")]""")));

        shared.Should().NotBe(GateKey(WithInnerLinks(Links)));
    }

    [Fact]
    public void The_pipeline_and_descriptor_generators_share_one_client_index()
    {
        var compilation = Run(LinkedExposedOperation).Output;

        new ExternalHandlerIndex([], compilation).GatewayClients.Should().BeSameAs(GatewayForward.GetClientIndex(compilation));
    }

    [Fact]
    public void A_companions_operation_lookup_that_finds_no_clients_is_accepted_and_reports_none_missing()
    {
        var compilation = Run(LinkedExposedOperation).Output;
        var operation = OperationModel.Create(compilation.GetTypeByMetadataName("Gateway.ArchiveGatewayWidgetCommand")!);
        var plan = new DescriptorPlan(operation);

        new GatewayModule().ContributeToDescriptor(new DescriptorContributorContext(operation, plan, new CompanionLookup()));

        // The lookup cannot say which clients there are, which is not that there are none (BPGW038).
        plan.Diagnostics.Should().BeEmpty();
    }

    private static ExposeGeneratorTests.AllGeneratorsRun RunAgainst(string innerSource, string gatewayOperation, params string[] extraSources)
    {
        const string ArchiveClient = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class WidgetApi;
            }
            """;

        var gateway = "namespace Gateway\n{\n    using Blueprint.Model;\n    using Blueprint.Model.Attributes;\n\n" + gatewayOperation + "\n}";
        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(innerSource, "InnerContract");

        return ExposeGeneratorTests.RunAllGenerators([ArchiveClient, gateway, AppSource, .. extraSources], contract);
    }

    /// <summary>
    /// An operation of another service than the inner one, declared in another assembly than the inner contract, with the
    /// links given, and the client that includes it.
    /// </summary>
    private static string OtherService(string links)
    {
        return $$"""
            namespace Elsewhere
            {
                using Blueprint;
                using Blueprint.HttpClient;
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                {{links}}
                [HttpPost]
                public partial class FindWidgetCommand : ICommand<Inner.WidgetResult>
                {
                    public string Id { get; set; } = "";
                }

                [BlueprintClient]
                [BlueprintClientInclude(typeof(FindWidgetCommand))]
                public partial class OtherApi;
            }
            """;
    }

    /// <summary>
    /// A second inner operation, beside the one the gateway forwards to, with the links given.
    /// </summary>
    private static string PurgeWidget(string links)
    {
        return $$"""
            {{links}}
            [HttpPost]
            public partial class PurgeWidgetCommand : ICommand<WidgetResult>
            {
                public string Id { get; set; } = "";
            }
            """;
    }

    private static string WithInnerLinks(string links, string otherOperation = "")
    {
        return $$"""
            namespace Inner
            {
                using Blueprint;
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                public class WidgetResult : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                public class OtherResult : ApiResource
                {
                    public string Id { get; set; } = "";
                }

                {{links}}
                [HttpPost]
                public partial class ArchiveWidgetCommand : ICommand<WidgetResult>
                {
                    public string Id { get; set; } = "";
                }

                {{otherOperation}}
            }
            """;
    }

    /// <summary>
    /// The incremental key of the gateway operation's gate, against an inner contract as given.
    /// </summary>
    private static string GateKey(string innerSource, params string[] extraSources)
    {
        const string Gateway = """
            namespace Gateway
            {
                using Blueprint.Model;
                using Blueprint.Model.Attributes;

                [Expose<Inner.ArchiveWidgetCommand>]
                [AllowAnonymous]
                [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
                [Link(typeof(Inner.OtherResult), "/gateway/others/{Id}/archive", Rel = "archive-other")]
                [HttpPost]
                public partial class ArchiveGatewayWidgetCommand : ICommand<Inner.WidgetResult>;
            }
            """;

        const string KeyClient = """
            namespace Gateway
            {
                using Blueprint.HttpClient;

                [BlueprintClient]
                [BlueprintClientInclude(typeof(Inner.ArchiveWidgetCommand))]
                public partial class WidgetApi;
            }
            """;

        var contract = TestHelpers.CreateReferenceFromSource<OperationDescriptorSourceGenerator>(innerSource, "InnerContract");
        var run = ExposeGeneratorTests.RunAllGenerators([KeyClient, Gateway, AppSource, .. extraSources], contract);

        return OperationDescriptorSourceGenerator.GetUpstreamLinkGateKey(run.Output.GetTypeByMetadataName("Gateway.ArchiveGatewayWidgetCommand")!, run.Output);
    }

    /// <summary>
    /// A hand-written operation, with its handler, whose links are gated on <paramref name="inner"/> with no rel of its own.
    /// </summary>
    private static string HandWrittenArchive(string inner)
    {
        return $$"""
            [UpstreamLinks<{{inner}}>]
            [AllowAnonymous]
            [Link(typeof(Inner.WidgetResult), "/gateway/widgets/{Id}/archive", Rel = "archive")]
            [HttpPost]
            public partial class ArchiveHandWrittenWidgetCommand : ICommand<Inner.WidgetResult>
            {
                public string Id { get; set; } = "";
            }

            public class ArchiveHandWrittenWidgetCommandHandler
            {
                public Inner.WidgetResult Handle(ArchiveHandWrittenWidgetCommand command) => new Inner.WidgetResult();
            }
            """;
    }

    private static ExposeGeneratorTests.AllGeneratorsRun Run(string gatewayOperation, params string[] extraSources)
    {
        var gateway = "namespace Gateway\n{\n    using Blueprint.Model;\n    using Blueprint.Model.Attributes;\n\n" + gatewayOperation + "\n}";

        return ExposeGeneratorTests.RunAllGenerators([ClientSource, gateway, AppSource, .. extraSources], _innerContract.Value);
    }

    /// <summary>
    /// The statements of the operation's generated descriptor that set the upstream gate.
    /// </summary>
    private static string Gate(ExposeGeneratorTests.AllGeneratorsRun run, string operation)
    {
        var lines = run.Source("Gateway." + operation + "_Descriptor.g.cs").Split('\n');
        var start = Array.FindIndex(lines, static l => l.Contains("UpstreamLinkGateFeatureData"));
        start.Should().BeGreaterThanOrEqualTo(0, "the descriptor sets the upstream gate");
        var end = Array.FindIndex(lines, start, static l => l.TrimEnd().EndsWith(");", StringComparison.Ordinal));

        return string.Join("\n", lines[start..(end + 1)]).Replace("\r", string.Empty);
    }

    /// <summary>
    /// A lookup as a companion generator wrote one before gateway gating: the interface's members and no others.
    /// </summary>
    private sealed class CompanionLookup : IOperationLookup
    {
        public OperationModel? FindByMetadataName(string metadataName)
        {
            return null;
        }

        public OperationModel? Find(INamedTypeSymbol typeSymbol)
        {
            return null;
        }

        public INamedTypeSymbol? FindTypeByMetadataName(string metadataName)
        {
            return null;
        }

        public IReadOnlyList<SelfLinkBindingInfo> FindSelfLinksForResourceType(INamedTypeSymbol resourceType)
        {
            return [];
        }

        public SemanticModel? GetSemanticModel(SyntaxTree syntaxTree)
        {
            return null;
        }
    }
}
