using System.Collections.Immutable;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Blueprint.Migration.Analyzers.Tests;

public sealed class LegacyActivationAnalyzerTests
{
    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_calls_addopenapi_then_reports_bpmig001_on_the_invocation()
    {
        const string source = """
            namespace Legacy.Blueprint;

            public sealed class BlueprintApiBuilder
            {
            }

            public sealed class OpenApiOptions
            {
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddOpenApi(this BlueprintApiBuilder pipelineBuilder)
                    => pipelineBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddOpenApi();
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG001");

        var diagnostic = diagnostics[0];
        diagnostic.GetMessage().Should().Contain("AddOpenApi");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(20);
    }

    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_configures_addopenapi_then_does_not_report_bpmig001()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            public sealed class BlueprintApiBuilder
            {
            }

            public sealed class OpenApiOptions
            {
                public string? Title { get; set; }
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddOpenApi(
                    this BlueprintApiBuilder pipelineBuilder,
                    Action<OpenApiOptions> configure)
                    => pipelineBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddOpenApi(options => options.Title = "Legacy");
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "BPMIG001");
    }

    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_configures_addopenapi_then_reports_bpmig100_with_configureopenapi_guidance()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            public sealed class BlueprintApiBuilder
            {
            }

            public sealed class OpenApiOptions
            {
                public string? Title { get; set; }
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddOpenApi(
                    this BlueprintApiBuilder pipelineBuilder,
                    Action<OpenApiOptions> configure)
                    => pipelineBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddOpenApi(options => options.Title = "Legacy");
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG100");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG100");
        diagnostic.GetMessage().Should().Contain("ConfigureOpenApi");
        diagnostic.GetMessage().Should().Contain("AddOpenApi");
    }

    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_calls_addhateoaslinks_then_reports_bpmig002_on_the_invocation()
    {
        const string source = """
            namespace Legacy.Blueprint;

            public sealed class BlueprintApiBuilder
            {
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddHateoasLinks(this BlueprintApiBuilder apiBuilder)
                    => apiBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddHateoasLinks();
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG002");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG002");
        diagnostic.GetMessage().Should().Contain("AddHateoasLinks");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(16);
    }

    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_calls_addauthorisation_then_reports_bpmig003_on_the_invocation()
    {
        const string source = """
            namespace Legacy.Blueprint;

            public sealed class BlueprintApiBuilder
            {
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddAuthorisation(this BlueprintApiBuilder apiBuilder)
                    => apiBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddAuthorisation();
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG003");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG003");
        diagnostic.GetMessage().Should().Contain("AddAuthorisation");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(16);
    }

    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_configures_addauthorisation_then_does_not_report_bpmig003()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            public sealed class BlueprintApiBuilder
            {
            }

            public sealed class BlueprintAuthorisationBuilder
            {
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddAuthorisation(
                    this BlueprintApiBuilder apiBuilder,
                    Action<BlueprintAuthorisationBuilder> configure)
                    => apiBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddAuthorisation(_ => { });
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "BPMIG003");
    }

    [Xunit.Fact]
    public async Task When_legacy_blueprint_builder_configures_addauthentication_then_reports_bpmig101_with_configuration_guidance()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            public sealed class BlueprintApiBuilder
            {
            }

            public sealed class BlueprintAuthenticationBuilder
            {
            }

            public static class BlueprintApiBuilderExtensions
            {
                public static BlueprintApiBuilder AddAuthentication(
                    this BlueprintApiBuilder apiBuilder,
                    Action<BlueprintAuthenticationBuilder> configure)
                    => apiBuilder;
            }

            public static class ConsumerConfiguration
            {
                public static void Configure(BlueprintApiBuilder builder)
                {
                    builder.AddAuthentication(_ => { });
                }
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG101");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG101");
        diagnostic.GetMessage().Should().Contain("AddAuthentication");
        diagnostic.GetMessage().Should().Contain("configuration");
    }

    [Xunit.Fact]
    public async Task When_legacy_operation_uses_fromresource_then_reports_bpmig200_with_fromresource_guidance()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
            public sealed class FromResourceAttribute : Attribute
            {
                public FromResourceAttribute(Type operationType, string resourceKeyTemplate)
                {
                }
            }

            public sealed class AccountLookupQuery
            {
            }

            [FromResource(typeof(AccountLookupQuery), "{Auth:AccountId}")]
            public sealed class AccountCommand
            {
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG200");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG200");
        diagnostic.GetMessage().Should().Contain("FromResource");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(16);
    }

    [Xunit.Fact]
    public async Task When_legacy_operation_uses_auth_placeholder_then_reports_bpmig201_at_the_placeholder_literal()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
            public sealed class FromResourceAttribute : Attribute
            {
                public FromResourceAttribute(Type operationType, string resourceKeyTemplate)
                {
                }
            }

            public sealed class AccountLookupQuery
            {
            }

            [FromResource(typeof(AccountLookupQuery), "{Auth:AccountId}")]
            public sealed class AccountCommand
            {
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG201");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG201");
        diagnostic.GetMessage().Should().Contain("{Auth:");
        diagnostic.GetMessage().Should().Contain("dot-notation");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(16);
    }

    [Xunit.Fact]
    public async Task When_legacy_operation_uses_three_argument_resource_then_reports_bpmig203_on_the_attribute()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            [AttributeUsage(AttributeTargets.Class)]
            public sealed class ResourceAttribute : Attribute
            {
                public ResourceAttribute(string noun, string verb, string resourceKeyTemplate)
                {
                }
            }

            [Resource("Account", "Read", "/Tenants/{TenantId}")]
            public sealed class GetAccountQuery
            {
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().ContainSingle(static diagnostic => diagnostic.Id == "BPMIG203");

        var diagnostic = diagnostics.Single(static candidate => candidate.Id == "BPMIG203");
        diagnostic.GetMessage().Should().Contain("Resource");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(12);
    }

    [Xunit.Fact]
    public async Task When_legacy_operation_uses_two_argument_resource_then_does_not_report_bpmig203()
    {
        const string source = """
            namespace Legacy.Blueprint;

            using System;

            [AttributeUsage(AttributeTargets.Class)]
            public sealed class ResourceAttribute : Attribute
            {
                public ResourceAttribute(string noun, string verb)
                {
                }
            }

            [Resource("Account", "Read")]
            public sealed class GetAccountQuery
            {
            }
            """;

        var diagnostics = await GetDiagnosticsAsync(source);

        diagnostics.Should().NotContain(static diagnostic => diagnostic.Id == "BPMIG203");
    }

    private static async Task<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            assemblyName: "LegacyBlueprintMigrationTests",
            syntaxTrees: [syntaxTree],
            references: AppDomain.CurrentDomain.GetAssemblies()
                .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrWhiteSpace(assembly.Location))
                .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location)),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzers = typeof(Blueprint.Migration.Analyzers.MigrationDiagnosticDescriptors).Assembly
            .GetTypes()
            .Where(static type => !type.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(type))
            .Select(static type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!)
            .ToImmutableArray();

        if (analyzers.IsDefaultOrEmpty)
        {
            return ImmutableArray<Diagnostic>.Empty;
        }

        var compilationWithAnalyzers = compilation.WithAnalyzers(analyzers);
        return await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
