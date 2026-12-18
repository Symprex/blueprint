using System.Text;
using Blueprint.SourceGenerator.Emit;
using Blueprint.SourceGenerator.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Blueprint.SourceGenerator.Generators.ApiResources;

/// <summary>
/// Incremental source generator that fills in the <c>Object</c> property for API resource types, and the
/// <c>VisitNestedResources</c> override through which the host links the resources one holds in its properties.
/// </summary>
/// <remarks>
/// The visit is generated here, per resource type, rather than by a pipeline module: what a resource holds is a property of
/// its type, not of an operation, and a resource is linked wherever it is returned. Generated in the assembly that declares
/// the resource (a contract assembly included), it is a virtual override, so the runtime type of a nested value decides its
/// walk with no reflection and nothing for the trimmer or AOT to keep.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class ApiResourceSourceGenerator : IIncrementalGenerator, ITrackedSourceGenerator
{
    private static readonly DiagnosticDescriptor _missingPartialModifierRule = new(
        id: "BP001",
        title: "Class should be partial for optimized Object property",
        messageFormat: "The class '{0}' should be partial to generate an optimized Object property override; without partial, the base virtual implementation uses reflection at runtime",
        category: "ApiResourceSourceGenerator",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _missingPartialForNestedResourcesRule = new(
        id: "BP014",
        title: "Class holding resources must be partial for them to be linked",
        messageFormat: "The class '{0}' must be partial so that the resources its properties hold are linked; without partial they would be written with no links",
        category: "ApiResourceSourceGenerator",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _deferredSequenceOfResourcesRule = new(
        id: "BP015",
        title: "Property that may hold resources must be a materialised collection",
        messageFormat: "The property '{1}' of '{0}' is a deferred sequence ('{2}') that may hold resources, which cannot be linked without enumerating it twice; declare it as IReadOnlyList<T> and materialise it with .ToList()",
        category: "ApiResourceSourceGenerator",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <inheritdoc />
    public string[] StageNames { get; } = StageHelpers.FindAll(typeof(Stages));

    /// <summary>
    /// Configures syntax discovery and source emission for partial API resource types.
    /// </summary>
    /// <param name="context">The incremental generator initialization context.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var classDeclarations = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (s, _) => s is ClassDeclarationSyntax { BaseList: not null },
                transform: static (ctx, _) => Transform(ctx))
            .Where(static m => m != null)
            .WithTrackingName(Stages.InitialExtraction);

        context.RegisterDiagnosticOutput(classDeclarations.Select(static (result, _) => result!.Diagnostics));

        context.RegisterSourceOutput(
            classDeclarations,
            static (spc, result) =>
            {
                if (result!.Value is not { } classToGenerate)
                {
                    return;
                }

                if (classToGenerate.NeedsObject)
                {
                    spc.AddSource(
                        GeneratedNamespace.Qualify(classToGenerate.Namespace, $"{classToGenerate.ClassName}_ObjectProperty.g.cs"),
                        SourceText.From(GenerateObjectProperty(classToGenerate), Encoding.UTF8));
                }

                if (classToGenerate.NestedVisitBody is { } nestedVisitBody)
                {
                    spc.AddSource(
                        GeneratedNamespace.Qualify(classToGenerate.Namespace, $"{classToGenerate.ClassName}_NestedResources.g.cs"),
                        SourceText.From(GenerateNestedResourceVisit(classToGenerate, nestedVisitBody), Encoding.UTF8));
                }
            });
    }

    private static Result<ClassToGenerate>? Transform(GeneratorSyntaxContext ctx)
    {
        const string apiResourceSymbol = "Blueprint.Model.ApiResource";
        const string apiResourceCollectionSymbol = "Blueprint.Model.IApiResourceCollection";
        const string resourceObjectNameAttribute = "Blueprint.Model.Attributes.ResourceObjectNameAttribute";
        const string jsonSchemaAttribute = "NJsonSchema.Annotations.JsonSchemaAttribute";

        var classNode = (ClassDeclarationSyntax)ctx.Node;
        var model = ctx.SemanticModel.GetDeclaredSymbol(classNode);

        if (model is null || !model.InheritsFrom(apiResourceSymbol) || model.IsAbstract)
        {
            return null;
        }

        // A class that already implements Object keeps its own; one that holds no resource, or visits them itself, needs no
        // visit written.
        var needsObject = !model.HasConcreteProperty("Object");
        var deferredSequences = new List<NestedResourceVisitPlanner.DeferredSequence>();
        var nestedVisitBody = NestedResourceVisitPlanner.OverridesVisit(model) ? null : NestedResourceVisitPlanner.Plan(model, deferredSequences);

        // A deferred sequence is reported whether or not the class is partial: making it partial alone would not link it.
        var diagnostics = deferredSequences
            .Select(d => new DiagnosticInfo(
                _deferredSequenceOfResourcesRule,
                d.Location ?? classNode.Identifier.GetLocation(),
                [model.Name, d.Path, d.TypeName]))
            .ToList();

        if (!needsObject && nestedVisitBody is null && diagnostics.Count == 0)
        {
            return null;
        }

        var isPartial = classNode.Modifiers.Any(SyntaxKind.PartialKeyword);

        if (!isPartial || diagnostics.Count > 0)
        {
            if (!isPartial && needsObject)
            {
                diagnostics.Add(new DiagnosticInfo(_missingPartialModifierRule, classNode.Identifier.GetLocation(), [model.Name]));
            }

            if (!isPartial && nestedVisitBody is not null)
            {
                diagnostics.Add(new DiagnosticInfo(_missingPartialForNestedResourcesRule, classNode.Identifier.GetLocation(), [model.Name]));
            }

            return Result<ClassToGenerate>.Failure(diagnostics.ToArray());
        }

        // Check for explicit [ResourceObjectName("name")] or [JsonSchema("Name")] overrides
        var explicitName = GetExplicitObjectName(model, resourceObjectNameAttribute, jsonSchemaAttribute);

        return Result.Success(
            new ClassToGenerate(
                model.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                GeneratedNamespace.Of(model),
                model.Name,
                model.ImplementsInterface(apiResourceCollectionSymbol),
                explicitName,
                needsObject,
                nestedVisitBody));
    }

    /// <summary>
    /// Checks for <c>[ResourceObjectName]</c> or <c>[JsonSchema]</c> attributes and extracts
    /// the explicit object name if present. <c>[ResourceObjectName]</c> takes priority.
    /// </summary>
    private static string? GetExplicitObjectName(INamedTypeSymbol model, string resourceObjectNameAttr, string jsonSchemaAttr)
    {
        foreach (var attr in model.GetAttributes())
        {
            var attrClass = attr.AttributeClass?.ToDisplayString();

            if (attrClass == resourceObjectNameAttr && attr.ConstructorArguments.Length >= 1)
            {
                var name = attr.ConstructorArguments[0].Value as string;
                if (!string.IsNullOrEmpty(name))
                {
                    return name;
                }
            }
        }

        // Fallback to [JsonSchema("Name")] for backward compatibility
        foreach (var attr in model.GetAttributes())
        {
            var attrClass = attr.AttributeClass?.ToDisplayString();

            if (attrClass == jsonSchemaAttr && attr.ConstructorArguments.Length >= 1)
            {
                var name = attr.ConstructorArguments[0].Value as string;
                if (!string.IsNullOrEmpty(name))
                {
                    return name!.LegacyCamelize();
                }
            }
        }

        return null;
    }

    private static string GenerateObjectProperty(ClassToGenerate classToGenerate)
    {
        var namespaceName = classToGenerate.Namespace;
        var classNameWithGenerics = classToGenerate.FullClassName;

        // Named as ApiResource.GetTypeName names a resource, which is legacy Blueprint's rule, so that a resource's $object
        // and its events' eventId and resourceObject agree.
        var objectType = classToGenerate.ExplicitName ?? classToGenerate.ClassName.ToLegacyResourceTypeName();

        if (classToGenerate.IsEnumerable)
        {
            objectType = $"list.{objectType}";
        }

        // A global-namespace resource has no namespace block; its body keeps the indentation, which C# ignores.
        var (namespaceLine, openBrace, closeBrace) = namespaceName.Length == 0
            ? (string.Empty, string.Empty, string.Empty)
            : ($"namespace {namespaceName}", "{", "}");

        return $$"""
                 #nullable enable

                 {{namespaceLine}}
                 {{openBrace}}
                     /// <remarks>
                     /// The object type of this resource is "{{objectType}}".
                     /// </remarks>
                     public partial class {{classNameWithGenerics}}
                     {
                         /// <inheritdoc />
                         [global::System.Text.Json.Serialization.JsonPropertyName("$object")]
                         public override string Object => "{{objectType}}";
                     }
                 {{closeBrace}}
                 """;
    }

    /// <summary>
    /// Renders the resource's <c>VisitNestedResources</c> override, which hands the host's link step every property value
    /// that may hold a resource (see <see cref="NestedResourceVisitPlanner"/>). The partial declaration carries no
    /// accessibility, so it fits a resource of any.
    /// </summary>
    private static string GenerateNestedResourceVisit(ClassToGenerate classToGenerate, string body)
    {
        var writer = new SourceWriter(IndentStyle.Spaces);

        writer.AppendLine("#nullable enable");
        writer.NewLine();

        void WriteClass(ICodeWriter classWriter)
        {
            classWriter.Block($"partial class {classToGenerate.FullClassName}", typeWriter =>
            {
                typeWriter.AppendLine("/// <inheritdoc />");
                typeWriter.Block(
                    "public override void VisitNestedResources(global::Blueprint.Model.INestedResourceVisitor visitor)",
                    methodWriter => NestedResourceVisitPlanner.AppendRendered(methodWriter, body));
            });
        }

        if (classToGenerate.Namespace.Length == 0)
        {
            WriteClass(writer);
        }
        else
        {
            writer.Block($"namespace {classToGenerate.Namespace}", WriteClass);
        }

        return writer.Render();
    }

    /// <summary>
    /// Captures the minimal metadata needed to render the generated <c>Object</c> and <c>VisitNestedResources</c> overrides
    /// for an API resource.
    /// </summary>
    /// <param name="FullClassName">The resource type name as it should appear in generated code.</param>
    /// <param name="Namespace">The containing namespace for the generated partial type.</param>
    /// <param name="ClassName">The simple class name used to derive the resource object name.</param>
    /// <param name="IsEnumerable">Indicates whether the resource represents a collection payload.</param>
    /// <param name="ExplicitName">An explicit object name from <c>[ResourceObjectName]</c> or <c>[JsonSchema]</c>, or null for type-name derivation.</param>
    /// <param name="NeedsObject">Whether the resource has no <c>Object</c> of its own, so one is generated.</param>
    /// <param name="NestedVisitBody">The rendered statements of the <c>VisitNestedResources</c> override, or null when none is generated.</param>
    private record ClassToGenerate(string FullClassName, string Namespace, string ClassName, bool IsEnumerable, string? ExplicitName, bool NeedsObject, string? NestedVisitBody);

    /// <summary>
    /// The names of the <see cref="ApiResourceSourceGenerator"/> stages, used in particular to test for the
    /// cacheability of the generator.
    /// </summary>
    private static class Stages
    {
        public const string InitialExtraction = nameof(InitialExtraction);
    }
}
