using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.Descriptors;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Blueprint.SourceGenerator.Tests.Generators.OperationDescriptor;

public class OperationDescriptorSourceGeneratorTestsContractOnlyCompilationTests
{
    [Fact]
    public void When_contract_only_compilation_lacks_operation_result_then_descriptor_generator_still_succeeds_for_plain_contracts()
    {
        var compilation = CreateContractOnlyCompilation("""
            using Blueprint.Model;

            namespace TestNamespace;

            public partial class IncludedOperation : IQuery<string> {}
            """);
        var generator = new OperationDescriptorSourceGenerator();
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

        diagnostics.Should().BeEmpty();
        outputCompilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var descriptorSource = outputCompilation.SyntaxTrees
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("IncludedOperationDescriptor"));

        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("OperationDiscoveryFeatureData");
        descriptorSource.Should().Contain("WellKnownFeatureData.DefaultFailureOutcomes");
        descriptorSource.Should().NotContain("OperationResultOutcomesFeatureData");
    }

    [Fact]
    public void When_contract_only_compilation_declares_a_permissioned_operation_then_its_descriptor_compiles()
    {
        // The execution resolver once named a Blueprint.Runtime type, so a contract assembly with [Resource] stopped compiling
        var compilation = CreateContractOnlyCompilation("""
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            namespace TestNamespace;

            [Resource("widget", "read", "/accounts/{TenantId:Auth.AccountId}/widgets/{Number}")]
            public partial class PermissionedContractOperation : IQuery<string>
            {
                public string? TenantId { get; set; }

                public int Number { get; set; }
            }
            """);
        var generator = new OperationDescriptorSourceGenerator();
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

        diagnostics.Should().BeEmpty();
        outputCompilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        outputCompilation.SyntaxTrees
            .Select(static tree => tree.ToString())
            .Single(static source => source.Contains("PermissionedContractOperationDescriptor"))
            .Should().Contain("OperationExecutionAuthorizationFeatureData", "a runtime consumer checks an instance through it");
    }

    [Fact]
    public void When_a_permissioned_operations_namespace_shadows_Blueprint_then_its_descriptor_compiles()
    {
        // Inside Acme.Blueprint an unqualified Blueprint.Model names Acme.Blueprint.Model, so the resolver must say global::
        var compilation = CreateContractOnlyCompilation("""
            using Blueprint.Model;
            using Blueprint.Model.Attributes;

            namespace Acme.Blueprint;

            [Resource("widget", "read", "/widgets/{Id}")]
            [Resource("widget", "list")]
            public partial class ShadowedPermissionedOperation : IQuery<string>
            {
                public string? Id { get; set; }
            }
            """);
        var generator = new OperationDescriptorSourceGenerator();
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

        diagnostics.Should().BeEmpty();
        outputCompilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    private static CSharpCompilation CreateContractOnlyCompilation(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var runtimeAssemblyPath = typeof(Blueprint.OperationResult).Assembly.Location;
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrWhiteSpace(assembly.Location))
            .Where(assembly => !string.Equals(assembly.Location, runtimeAssemblyPath, StringComparison.OrdinalIgnoreCase))
            .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location))
            .ToList();

        references.Add(MetadataReference.CreateFromFile(typeof(Blueprint.Model.IOperation).Assembly.Location));
        references.Add(MetadataReference.CreateFromFile(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute).Assembly.Location));

        return CSharpCompilation.Create(
            assemblyName: "OperationDescriptorSourceGeneratorContractOnlyTests",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
