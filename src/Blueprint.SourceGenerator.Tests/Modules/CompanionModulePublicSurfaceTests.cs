using AwesomeAssertions;
using Blueprint.SourceGenerator.Modules;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Blueprint.SourceGenerator.Tests.Modules;

/// <summary>
/// Proves the companion-package extension surface is usable from an assembly that is not a friend of the generator.
/// </summary>
public sealed class CompanionModulePublicSurfaceTests
{
    private const string CompanionSource = """
        using System;
        using System.Collections.Generic;
        using Blueprint.SourceGenerator.Emit;
        using Blueprint.SourceGenerator.Generators.Pipelines;
        using Blueprint.SourceGenerator.Modules;
        using Blueprint.SourceGenerator.Planning;
        using Microsoft.CodeAnalysis;

        namespace Companion.Generator;

        public sealed class CompanionDescriptorContributor : IDescriptorContributor
        {
            public string ContributorId => "companion.descriptor";

            public int Order => 0;

            public bool IsUnique => true;

            public IReadOnlyList<string> DependsOn => Array.Empty<string>();

            public void ContributeToDescriptor(DescriptorContributorContext context)
            {
                context.AddRenderStep(writer => writer.AppendLine("// companion render step"));
                context.AddOperationMemberStep(operationClass => operationClass.AddProperty("Companion", Accessibility.Public));
            }
        }

        public sealed class CompanionExceptionTranslationContributor : IExceptionTranslationContributor
        {
            public string ContributorId => "companion.translation";

            public int Order => 0;

            public bool IsUnique => true;

            public IReadOnlyList<string> DependsOn => Array.Empty<string>();

            public void ContributeToExceptionTranslation(ExceptionTranslationContributorContext context)
            {
                context.AddTranslator(new CompanionTranslator());
                context.AddTranslators(new IPipelineExceptionTranslator[] { new CompanionTranslator() });
                _ = context.GetTranslators();
            }
        }

        public static class CompanionSurface
        {
            public static void Use(
                ClassBuilder cls,
                DescriptorPlan descriptorPlan,
                PipelinePlan pipelinePlan,
                PipelineContributorContext pipelineContext,
                ICodeWriter writer,
                GeneratorExecutionContext generatorContext,
                SourceProductionContext productionContext,
                ITypeSymbol type,
                AttributeData attribute)
            {
                cls.AddMethod("Helper").AddParameter("int", "value").WithBody(body =>
                {
                    body.If("value > 0").WithBody(inner => inner.AppendLine("return;"));
                    _ = body.Switch("value").AddCase("1");
                    body.ForEach("item", "items");
                });

                pipelineContext.AddDeferredClassMember(member => member.AddProperty("Deferred"));
                pipelinePlan.AddDeferredClassMember(member => member.AddProperty("Deferred"));
                _ = pipelinePlan.DeferredClassMembers;
                descriptorPlan.Render(writer);
                descriptorPlan.RenderOperationMembers(cls);

                generatorContext.AddSource(cls);
                productionContext.AddSource(cls);

                _ = type.GetQualifiedTypeName();
                _ = type.IsNullable();
                _ = attribute.GetAttributeValueByName("Name");
                _ = CompilerWarnings.CS0169;
                _ = EntityType.Class;
            }
        }

        public sealed class CompanionTranslator : IPipelineExceptionTranslator
        {
            public string TranslatorId => "companion";

            public string HandledExceptionTypeName => "global::System.InvalidOperationException";

            public IReadOnlyList<string> OwnedExceptionTypeNames => Array.Empty<string>();

            public string ResultTypeName => "global::System.Object";

            public int Order => 0;

            public bool IsFallback => false;

            public void WriteCatchBlock(ICodeWriter writer, bool isPipelineAsync)
            {
                writer.AppendLine("// companion catch");
            }
        }
        """;

    [Fact]
    public void When_a_companion_assembly_implements_the_contributor_contracts_then_it_compiles_against_the_public_surface()
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(IDescriptorContributor).Assembly.Location));

        var compilation = CSharpCompilation.Create(
            "Companion.Generator",
            [CSharpSyntaxTree.ParseText(CompanionSource)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())
            .ToList();

        errors.Should().BeEmpty("a companion generator package outside the friend assembly must be able to use the contributor surface");
    }
}
