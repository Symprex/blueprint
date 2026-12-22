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
/// <c>WalkChildren</c> override through which the host's <c>ResourceWalker</c> reaches, and links, the resources one holds in
/// its properties.
/// </summary>
/// <remarks>
/// The walk step is generated here, per resource type, rather than by a pipeline module: what a resource holds is a property of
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
        messageFormat: "The class '{0}' must be partial so that the resources held in the properties of '{1}' are linked; without partial they would be written with no links",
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

                if (classToGenerate.WalkChildrenBody is { } walkChildrenBody)
                {
                    spc.AddSource(
                        WalkChildrenHintName(classToGenerate),
                        SourceText.From(GenerateWalkChildren(classToGenerate, walkChildrenBody), Encoding.UTF8));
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

        if (model is null || !model.InheritsFrom(apiResourceSymbol) || model.IsAbstract || !IsFirstDeclarationWithBaseList(model, classNode))
        {
            return null;
        }

        // A class that already implements Object keeps its own; one that holds no resource, or walks its children itself, needs
        // no walk step written.
        var needsObject = !model.HasConcreteProperty("Object");
        var deferredSequences = new List<ChildWalkPlanner.DeferredSequence>();
        var walkChildrenBody = ChildWalkPlanner.OverridesWalk(model) ? null : ChildWalkPlanner.Plan(model, deferredSequences);

        // A deferred sequence is reported whether or not the class is partial: making it partial alone would not link it.
        var diagnostics = deferredSequences
            .Select(d => new DiagnosticInfo(
                _deferredSequenceOfResourcesRule,
                d.Location ?? classNode.Identifier.GetLocation(),
                [model.Name, d.Path, d.TypeName]))
            .ToList();

        if (!needsObject && walkChildrenBody is null && diagnostics.Count == 0)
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

            if (!isPartial && walkChildrenBody is not null)
            {
                diagnostics.Add(new DiagnosticInfo(_missingPartialForNestedResourcesRule, classNode.Identifier.GetLocation(), [model.Name, model.Name]));
            }

            return Result<ClassToGenerate>.Failure(diagnostics.ToArray());
        }

        // A nested resource's override is written inside its containing types, so each must be partial to be reopened.
        if (walkChildrenBody is not null && FindContainingTypeNotPartial(model) is { } notPartial)
        {
            var location = notPartial.DeclaringSyntaxReferences
                .Select(static r => r.GetSyntax())
                .OfType<TypeDeclarationSyntax>()
                .Select(static d => d.Identifier.GetLocation())
                .FirstOrDefault() ?? classNode.Identifier.GetLocation();

            return Result<ClassToGenerate>.Failure(new[] { new DiagnosticInfo(_missingPartialForNestedResourcesRule, location, [notPartial.Name, model.Name]) });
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
                walkChildrenBody,
                string.Join("\n", GetContainingTypeDeclarations(model)),
                GetWalkChildrenHintStem(model)));
    }

    /// <summary>
    /// Whether <paramref name="classNode"/> is the first of <paramref name="model"/>'s declarations that discovery takes
    /// (one with a base list), so a resource split across several such <c>partial</c> declarations is generated once.
    /// </summary>
    private static bool IsFirstDeclarationWithBaseList(INamedTypeSymbol model, ClassDeclarationSyntax classNode)
    {
        var first = model.DeclaringSyntaxReferences
            .Select(static r => r.GetSyntax())
            .OfType<ClassDeclarationSyntax>()
            .FirstOrDefault(static d => d.BaseList is not null);

        return first is null || first == classNode;
    }

    /// <summary>
    /// The outermost type containing <paramref name="type"/> that is not declared <c>partial</c>, or <see langword="null"/>
    /// when every containing type is.
    /// </summary>
    private static INamedTypeSymbol? FindContainingTypeNotPartial(INamedTypeSymbol type)
    {
        INamedTypeSymbol? notPartial = null;

        for (var containing = type.ContainingType; containing is not null; containing = containing.ContainingType)
        {
            var isPartial = containing.DeclaringSyntaxReferences
                .Select(static r => r.GetSyntax())
                .OfType<TypeDeclarationSyntax>()
                .Any(static d => d.Modifiers.Any(SyntaxKind.PartialKeyword));

            if (!isPartial)
            {
                notPartial = containing;
            }
        }

        return notPartial;
    }

    /// <summary>
    /// The name, below its namespace, that <paramref name="type"/>'s walk is added under: the names of its containing types
    /// and its own, outermost first and joined with dots, each with its generic arity (<c>Outer`1.Envelope`2</c>), so that no
    /// two resources in one namespace share one.
    /// </summary>
    private static string GetWalkChildrenHintStem(INamedTypeSymbol type)
    {
        var names = new List<string>();

        for (var current = type; current is not null; current = current.ContainingType)
        {
            names.Insert(0, current.Arity == 0 ? current.Name : $"{current.Name}`{current.Arity}");
        }

        return string.Join(".", names);
    }

    /// <summary>
    /// The partial declarations that reopen the types containing <paramref name="type"/>, outermost first, such as
    /// <c>partial class Outer&lt;TKey&gt;</c>.
    /// </summary>
    private static IEnumerable<string> GetContainingTypeDeclarations(INamedTypeSymbol type)
    {
        var declarations = new List<string>();

        for (var containing = type.ContainingType; containing is not null; containing = containing.ContainingType)
        {
            var keyword = containing switch
            {
                { IsRecord: true, TypeKind: TypeKind.Struct } => "record struct",
                { IsRecord: true } => "record",
                { TypeKind: TypeKind.Struct } => "struct",
                { TypeKind: TypeKind.Interface } => "interface",
                _ => "class",
            };

            var typeParameters = containing.TypeParameters.Length == 0
                ? string.Empty
                : "<" + string.Join(", ", containing.TypeParameters.Select(static p => ChildWalkPlanner.Escape(p.Name))) + ">";

            declarations.Insert(0, $"partial {keyword} {ChildWalkPlanner.Escape(containing.Name)}{typeParameters}");
        }

        return declarations;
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
    /// Renders the resource's <c>WalkChildren</c> override, which hands the host's <c>ResourceWalker</c> every property value
    /// that may hold a resource (see <see cref="ChildWalkPlanner"/>). The partial declaration carries no
    /// accessibility, so it fits a resource of any.
    /// </summary>
    private static string GenerateWalkChildren(ClassToGenerate classToGenerate, string body)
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
                    "public override void WalkChildren(global::Blueprint.Model.ResourceWalker walker)",
                    methodWriter => ChildWalkPlanner.AppendRendered(methodWriter, body));
            });
        }

        // A nested resource is reached by reopening each type that contains it, outermost first.
        var containingTypes = classToGenerate.ContainingTypeDeclarations.Length == 0
            ? []
            : classToGenerate.ContainingTypeDeclarations.Split('\n');

        void WriteContained(ICodeWriter containedWriter, int index)
        {
            if (index == containingTypes.Length)
            {
                WriteClass(containedWriter);
                return;
            }

            containedWriter.Block(containingTypes[index], innerWriter => WriteContained(innerWriter, index + 1));
        }

        if (classToGenerate.Namespace.Length == 0)
        {
            WriteContained(writer, 0);
        }
        else
        {
            writer.Block($"namespace {classToGenerate.Namespace}", namespaceWriter => WriteContained(namespaceWriter, 0));
        }

        return writer.Render();
    }

    /// <summary>
    /// The name a resource's generated walk file is added under: its containing types' names before its own, each with its
    /// generic arity, so that two resources of one name in one namespace do not collide.
    /// </summary>
    private static string WalkChildrenHintName(ClassToGenerate classToGenerate)
    {
        return GeneratedNamespace.Qualify(classToGenerate.Namespace, $"{classToGenerate.WalkChildrenHintStem}_NestedResources.g.cs");
    }

    /// <summary>
    /// Captures the minimal metadata needed to render the generated <c>Object</c> and <c>WalkChildren</c> overrides
    /// for an API resource.
    /// </summary>
    /// <param name="FullClassName">The resource type name as it should appear in generated code.</param>
    /// <param name="Namespace">The containing namespace for the generated partial type.</param>
    /// <param name="ClassName">The simple class name used to derive the resource object name.</param>
    /// <param name="IsEnumerable">Indicates whether the resource represents a collection payload.</param>
    /// <param name="ExplicitName">An explicit object name from <c>[ResourceObjectName]</c> or <c>[JsonSchema]</c>, or null for type-name derivation.</param>
    /// <param name="NeedsObject">Whether the resource has no <c>Object</c> of its own, so one is generated.</param>
    /// <param name="WalkChildrenBody">The rendered statements of the <c>WalkChildren</c> override, or null when none is generated.</param>
    /// <param name="ContainingTypeDeclarations">The partial declarations reopening the types that contain a nested resource,
    /// outermost first and one to a line, or empty for a resource that is not nested.</param>
    /// <param name="WalkChildrenHintStem">The name, below its namespace, the walk is added under.</param>
    private record ClassToGenerate(
        string FullClassName,
        string Namespace,
        string ClassName,
        bool IsEnumerable,
        string? ExplicitName,
        bool NeedsObject,
        string? WalkChildrenBody,
        string ContainingTypeDeclarations,
        string WalkChildrenHintStem);

    /// <summary>
    /// The names of the <see cref="ApiResourceSourceGenerator"/> stages, used in particular to test for the
    /// cacheability of the generator.
    /// </summary>
    private static class Stages
    {
        public const string InitialExtraction = nameof(InitialExtraction);
    }
}
