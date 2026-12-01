using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// For an operation with an <c>[IdempotencyKey]</c> property, contributes a Validation render step that answers a repeat
/// of a request already answered from the <c>IIdempotencyStore</c>, and a PostExecution render step that records a
/// successful result before the unit of work save; and sets <c>IdempotencyKeyRequired</c> on the operation's descriptor
/// (ADR 0002). An operation without one is not touched.
/// </summary>
/// <remarks>
/// <para>
/// The lookup comes once the request is authorised and validated, so the caller is known and a refused or invalid request
/// is answered as before, and ahead of <see cref="UnitOfWorkModule"/>'s begin, so a replay begins no unit of work. A replay
/// returns there, without running the handler or anything after it, with its links made again through the link step's own
/// helper, as the link step would have made them (only for an operation exposed over HTTP, which alone has a link step).
/// </para>
/// <para>
/// The record is added ahead of <see cref="UnitOfWorkModule"/>'s save, inside the same success guard, so it is written by
/// that save, with the change, and only for a successful result. A nested execution does neither: its root owns the save.
/// </para>
/// <para>
/// The key is a property the operation, or a base of it, declares in source. A property an <c>[Expose&lt;TInner&gt;]</c>
/// forwarder is given from its inner operation is not among them, so a forwarder carries the key on without being opted in.
/// </para>
/// </remarks>
public sealed class IdempotencyKeyModule : IBlueprintSourceGeneratorModule, IDescriptorContributor, IPipelineContributor
{
    /// <inheritdoc />
    public string ModuleId => nameof(IdempotencyKeyModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(IdempotencyKeyModule);

    /// <inheritdoc />
    /// <remarks>
    /// After <see cref="HandlerExecutionModule"/> (0), the validation steps (0) and the authorisers (70), and before
    /// <see cref="UnitOfWorkModule"/> (900), whose begin and save the two steps must precede. The order alone says so:
    /// <see cref="IBlueprintContributor.DependsOn"/> is resolved per capability, and the handler module contributes no
    /// descriptor.
    /// </remarks>
    public int Order => 890;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } = [];

    /// <inheritdoc />
    public void ContributeToDescriptor(DescriptorContributorContext context)
    {
        if (FindIdempotencyKeyProperty(context.GetOperationTypeSymbol()) is null)
        {
            return;
        }

        context.AddRenderStep(static writer => writer.AppendLine("this.IdempotencyKeyRequired = true;"));
    }

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        var operationType = context.Operation.TypeSymbol;

        if (FindIdempotencyKeyProperty(operationType) is not { } keyProperty)
        {
            return;
        }

        var keyPropertyName = keyProperty.Name;
        var contentTypeName = GetReplayedContentTypeName(context, operationType);
        var makesLinks = HttpHostExposureHelper.HasHttpHostExposure(operationType);

        context.RequireAsync();
        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.AddRenderStep(PipelineStage.Validation, ctx => RenderReplay(ctx, keyPropertyName, contentTypeName, makesLinks));
        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, RenderRecord);
    }

    /// <summary>
    /// The operation's <c>[IdempotencyKey]</c> property, its own or one a base of it declares, or <see langword="null"/>
    /// when it has none.
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns>The property, or <see langword="null"/>.</returns>
    internal static IPropertySymbol? FindIdempotencyKeyProperty(INamedTypeSymbol operationType)
    {
        for (var current = operationType; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { IsStatic: false } property && property.GetAttributes().Any(static attribute =>
                        attribute.AttributeClass is { Name: "IdempotencyKeyAttribute" } attributeClass
                        && attributeClass.IsInNamespace("Blueprint", "Persistence")))
                {
                    return property;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The type a replay reads the stored content back as: the content of the operation's declared result, when every
    /// declared result a record can hold content for (an <c>OkResult&lt;T&gt;</c>, <c>CreatedResult&lt;T&gt;</c> or
    /// <c>AcceptedResult&lt;T&gt;</c>, or a plain value answered as an <c>OkResult&lt;T&gt;</c>) has the same; otherwise
    /// <c>object</c>, which reads the JSON as it was written, and which a result with no content never reads.
    /// </summary>
    private static string GetReplayedContentTypeName(PipelineContributorContext context, INamedTypeSymbol operationType)
    {
        if (OperationResultContractHelper.GetDeclaredOperationResultType(operationType) is not { } declared)
        {
            return "object";
        }

        var operationResultType = context.FindTypeByMetadataName("Blueprint.OperationResult");
        var members = OperationResultContractHelper.TryGetResultsUnionMembers(declared, out var unionMembers)
            ? unionMembers
            : [declared];

        string? contentTypeName = null;

        foreach (var member in members)
        {
            if (GetContentType(member, operationResultType) is not { } content)
            {
                continue;
            }

            var name = content.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            if (contentTypeName is not null && contentTypeName != name)
            {
                return "object";
            }

            contentTypeName = name;
        }

        return contentTypeName ?? "object";
    }

    private static ITypeSymbol? GetContentType(ITypeSymbol resultType, INamedTypeSymbol? operationResultType)
    {
        if (operationResultType is null || !OperationResultContractHelper.IsOperationResultType(resultType, operationResultType))
        {
            // A plain value, which the handler's result is wrapped in an OkResult<T> of. A nullable value type is read as
            // its underlying type: the content of a result is never null.
            return resultType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? nullable.TypeArguments[0]
                : resultType;
        }

        for (var current = resultType as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (current is { IsGenericType: true, TypeArguments.Length: 1, Name: "OkResult" or "CreatedResult" or "AcceptedResult" }
                && current.IsInNamespace("Blueprint", "Runtime", "Exec"))
            {
                return current.TypeArguments[0];
            }
        }

        return null;
    }

    private static void RenderReplay(PipelineRenderContext context, string keyPropertyName, string contentTypeName, bool makesLinks)
    {
        context.WriteBlankLine();
        context.WriteStatement("// [IdempotencyKey]: a repeat of a request already answered is answered again, without running its handler");
        context.WriteStatement($"var idempotentRequest = context.IsNested ? null : CreateIdempotentRequest(context, operation.{keyPropertyName}, \"{keyPropertyName}\");");
        context.WriteStatement($"if (idempotentRequest != null && await FindIdempotentReplayAsync<{contentTypeName}>(context, idempotentRequest, this.Logger).ConfigureAwait(false) is {{ }} idempotentReplay)");
        context.WriteStatement("{");

        if (makesLinks)
        {
            context.WriteStatement("    await PopulateHateoasLinksAsync(context.ServiceProvider, context, idempotentReplay).ConfigureAwait(false);");
        }

        context.WriteStatement("    return idempotentReplay;");
        context.WriteStatement("}");
    }

    private static void RenderRecord(PipelineRenderContext context)
    {
        context.WriteBlankLine();
        context.WriteStatement("if (idempotentRequest != null)");
        context.WriteStatement("{");
        context.WriteStatement("    AddIdempotencyRecord(context, idempotentRequest, handlerResult);");
        context.WriteStatement("}");
    }
}
