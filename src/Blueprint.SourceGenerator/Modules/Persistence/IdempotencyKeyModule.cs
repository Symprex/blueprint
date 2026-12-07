using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// For an operation with an <c>[IdempotencyKey]</c> property, contributes a Validation render step that answers a repeat
/// of a request already answered from the <c>IIdempotencyStore</c>, and a PostExecution render step that records a
/// successful result before the unit of work save; and sets <c>IdempotencyStoreRequired</c> on the operation's descriptor
/// (ADR 0003). An operation without one is not touched.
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
/// Nor is one marked <c>[IdempotencyKey(Forwarded = true)]</c>, which a hand-written forward binds to send on. Both are
/// still described in OpenAPI as the key they forward (<see cref="HasDocumentedIdempotencyKey"/>).
/// </para>
/// </remarks>
public sealed class IdempotencyKeyModule : IBlueprintSourceGeneratorModule, IDescriptorContributor, IPipelineContributor
{
    /// <summary>
    /// The most hours an <c>[IdempotencyKey]</c>'s <c>RetainForHours</c> may be: ten years.
    /// </summary>
    private const int MaxRetainForHours = 87600;

    /// <summary>
    /// The most characters a key may be, <c>IdempotencyKey.MaxLength</c>, which the generator cannot reference.
    /// </summary>
    private const int IdempotencyKeyMaxLength = 255;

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
        var operationType = context.GetOperationTypeSymbol();

        if (FindIdempotencyKeyProperty(operationType) is not null)
        {
            context.AddRenderStep(static writer => writer.AppendLine("this.IdempotencyStoreRequired = true;"));
        }

        // A stored, forwarded or exposed key marked Required: a request without it is a 400, and its header is required.
        if (HasRequiredIdempotencyKey(operationType))
        {
            context.AddRenderStep(static writer => writer.AppendLine("this.IdempotencyKeyForced = true;"));
        }

        // #242: a command that could declare a key, and does not, takes the app-wide one when its app opts in.
        if (IsAppWideIdempotencyKeyEligible(operationType, context.FindTypeByMetadataName))
        {
            context.AddRenderStep(static writer => writer.AppendLine("this.AppWideIdempotencyKeyEligible = true;"));
        }
    }

    /// <inheritdoc />
    public void ContributeToPipeline(PipelineContributorContext context)
    {
        var operationType = context.Operation.TypeSymbol;
        string requestExpression;
        string comment;

        if (FindIdempotencyKeyProperty(operationType) is { } keyProperty)
        {
            if (!Validate(context, operationType))
            {
                return;
            }

            var retainForHours = GetRetainForHours(keyProperty);
            requestExpression = $"context.IsNested ? null : CreateIdempotentRequest(context, operation.{Generators.Clients.OperationClientShape.EscapeIdentifier(keyProperty.Name)}, \"{keyProperty.Name}\"{(retainForHours is { } hours ? $", {hours}" : string.Empty)})";
            comment = "// [IdempotencyKey]: a repeat of a request already answered is answered again, without running its handler";
        }
        else if (IsAppWideIdempotencyKeyEligible(operationType, context.FindTypeByMetadataName))
        {
            // #242: the request's key, read only when the app opted in with UseIdempotencyKeys(); otherwise null, and the
            // pipeline runs as it would without these steps.
            // A property the command binds the header to itself holds the key as sent, quoted or not, so is left out of the
            // request hash as a declared key's property is: otherwise the same key sent quoted then bare would be a 422.
            requestExpression = "CreateAppWideIdempotentRequest(context"
                + string.Concat(FindIdempotencyKeyHeaderProperties(operationType).Select(static property => $", \"{property.Name}\""))
                + ")";
            comment = "// App-wide idempotency key (UseIdempotencyKeys()): a repeat of a request already answered is answered again, without running its handler";
        }
        else
        {
            // A key the operation only forwards, its own or one an [Expose] gateway is given: nothing is stored, but a
            // missing forced key, or an invalid one, is refused before anything is forwarded.
            if (DescribeRefusedForwardedKey(operationType) is { } refusal)
            {
                // A forwarded key is checked before anything is forwarded, which only an IdempotencyKey? can be, and
                // against IdempotencyKey's own lengths.
                context.AddDiagnostic(new DiagnosticInfo(
                    PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                    LocationInfo.CreateFrom(operationType.Locations.First()),
                    [operationType.Name, refusal]));
                return;
            }

            if (FindForwardedKeyName(operationType) is { } forwardedKeyName)
            {
                var access = Generators.Clients.OperationClientShape.EscapeIdentifier(forwardedKeyName);
                context.AddRenderStep(PipelineStage.Validation, ctx => ctx.WriteStatement($"ValidateForwardedIdempotencyKey(context, operation.{access});"));
            }

            return;
        }

        var contentTypeName = GetReplayedContentTypeName(context, operationType);
        var makesLinks = HttpHostExposureHelper.HasHttpHostExposure(operationType);

        context.RequireAsync();
        context.RequireVariable(
            new VariableKey(HandlerExecutionModule.HandlerResultTypeName, HandlerExecutionModule.HandlerResultPurpose),
            requiredBy: PipelineStage.PostExecution);

        context.AddRenderStep(PipelineStage.Validation, ctx => RenderReplay(ctx, comment, requestExpression, contentTypeName, makesLinks));
        context.AddSuccessGuardedRenderStep(PipelineStage.PostExecution, RenderRecord);
    }

    /// <summary>
    /// Whether the operation takes the app-wide idempotency key <c>UseIdempotencyKeys()</c> turns on (#242): a command that
    /// would be accepted with an <c>[IdempotencyKey]</c> property, and declares none. It can be rerun on a refused save (none
    /// of BPP009's refusals), is not <c>[AllowAnonymous]</c> (BPP010), and declares a result a record can hold (BPP012): a
    /// non-generic <c>ICommand</c>'s result is known only at run time, so could be one no record holds; and it
    /// declares no key of its own, stored or forwarded, and is not an <c>[Expose]</c> gateway or a declared forward, which
    /// send the key on rather than store it. It has no <c>IFormFile</c> property either, as the request hash does not cover
    /// an uploaded file's bytes, so two different uploads could be taken for a repeat. Any other operation is skipped, not
    /// refused, so an app can opt in with all of its existing commands.
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <param name="findType">Finds a type of the compilation by its metadata name.</param>
    /// <returns>Whether it is eligible.</returns>
    internal static bool IsAppWideIdempotencyKeyEligible(INamedTypeSymbol operationType, Func<string, INamedTypeSymbol?> findType)
    {
        return UnitOfWorkModule.IsCommand(operationType)
            && OperationResultContractHelper.GetDeclaredOperationResultType(operationType) is not null
            && !HasDocumentedIdempotencyKey(operationType)
            && OperationPropertyModelBuilder.FindExposedType(operationType, out _) is null
            && Gateway.DeclaredForward.FindForwardedType(operationType, out _) is null
            && UnitOfWorkModule.GetConcurrencyRerunRefusal(operationType) is null
            && !HasAttribute(operationType, "AllowAnonymousAttribute", "Blueprint", "Model", "Attributes")
            && !OperationPropertyModelBuilder.GetMembersWithContributed(operationType)
                .OfType<IPropertySymbol>()
                .Any(static p => !p.IsStatic && PropertyOwnershipModule.IsFormFileType(p.Type))
            && GetResultRefusal(findType, operationType) is null
            && GetUnrecordedResult(operationType) is null;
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
                if (member is IPropertySymbol { IsStatic: false } property && IsIdempotencyKey(property))
                {
                    return property;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Reports what an <c>[IdempotencyKey]</c> operation cannot honour, as compile errors (ADR 0003): BPP009 for an
    /// operation that cannot be rerun on a refused save, which the key brings with it, BPP010 under <c>[AllowAnonymous]</c>, BPP011 for a key
    /// property that is not one string or <c>IdempotencyKey?</c>, and BPP012 for a declared result a record cannot hold and a replay cannot rebuild.
    /// </summary>
    /// <returns>Whether the operation can be opted in.</returns>
    private static bool Validate(PipelineContributorContext context, INamedTypeSymbol operationType)
    {
        var operationLocation = LocationInfo.CreateFrom(operationType.Locations.First());
        var valid = true;

        // Only a rerun on a concurrency conflict replays the winner of two requests sent with one key. UnitOfWorkModule adds it
        // for a stored key, so an operation that cannot be rerun cannot store one.
        if (UnitOfWorkModule.GetConcurrencyRerunRefusal(operationType) is { } rerunRefusal)
        {
            context.AddDiagnostic(new DiagnosticInfo(PersistenceDiagnosticDescriptors.IdempotencyKeyCannotRerun, operationLocation, [operationType.Name, rerunRefusal]));
            valid = false;
        }

        if (HasAttribute(operationType, "AllowAnonymousAttribute", "Blueprint", "Model", "Attributes"))
        {
            context.AddDiagnostic(new DiagnosticInfo(PersistenceDiagnosticDescriptors.IdempotencyKeyOnAnonymousOperation, operationLocation, [operationType.Name]));
            valid = false;
        }

        var keyProperties = FindIdempotencyKeyProperties(operationType);

        if (keyProperties.Count > 1)
        {
            context.AddDiagnostic(new DiagnosticInfo(
                PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                operationLocation,
                [operationType.Name, $"more than one property has [IdempotencyKey] ({string.Join(", ", keyProperties.Select(static p => p.Name))}); an operation has one key"]));
            valid = false;
        }

        foreach (var property in keyProperties)
        {
            // The pipeline reads the key as operation.<Name>, which must be this property: not one a derived type declares
            // over it, and not an explicit interface implementation, which has no name to read it by.
            if (property.ExplicitInterfaceImplementations.Length > 0)
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                    operationLocation,
                    [operationType.Name, $"'{property.Name}' is an explicit interface implementation, which the pipeline cannot read; declare the key as a public property"]));
                valid = false;
            }
            else if (FindNearestMember(operationType, property.Name) is { } nearest && !SymbolEqualityComparer.Default.Equals(nearest, property))
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                    operationLocation,
                    [operationType.Name, $"'{nearest.ContainingType.Name}.{nearest.Name}' hides the [IdempotencyKey] property '{property.ContainingType.Name}.{property.Name}', so the pipeline would read the wrong member; move [IdempotencyKey] to the member that hides it, or remove it"]));
                valid = false;
            }
        }

        foreach (var property in keyProperties.Where(static p => !IsKeyType(p.Type)))
        {
            context.AddDiagnostic(new DiagnosticInfo(
                PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                operationLocation,
                [operationType.Name, DescribeWrongKeyType(property)]));
            valid = false;
        }

        foreach (var property in keyProperties)
        {
            if (DescribeOwnLengths(property) is { } ownLengths)
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                    operationLocation,
                    [operationType.Name, ownLengths]));
                valid = false;
            }

            if (GetForeignBinding(property) is { } binding)
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                    operationLocation,
                    [operationType.Name, $"'{property.Name}' has {binding}, but a key is always bound from the {PropertyOwnershipModule.IdempotencyKeyHeaderName} header; remove {binding}"]));
                valid = false;
            }
        }

        foreach (var property in keyProperties)
        {
            var retainForHours = GetRetainForHours(property);

            if (retainForHours is <= 0 or > MaxRetainForHours)
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    PersistenceDiagnosticDescriptors.IdempotencyKeyPropertyInvalid,
                    operationLocation,
                    [operationType.Name, $"RetainForHours on '{property.Name}' must be a positive number of hours, at most {MaxRetainForHours} (ten years); leave it unset to use the store-wide retention"]));
                valid = false;
            }
        }

        if (GetResultRefusal(context.FindTypeByMetadataName, operationType) is { } refusal)
        {
            context.AddDiagnostic(new DiagnosticInfo(PersistenceDiagnosticDescriptors.IdempotencyKeyResultNotReplayable, operationLocation, [operationType.Name, refusal]));
            valid = false;
        }
        else if (GetUnrecordedResult(operationType) is { } unrecorded)
        {
            // A warning, not a refusal: the key shipped accepted on such a result, which is safe, only never replayed.
            context.AddDiagnostic(new DiagnosticInfo(PersistenceDiagnosticDescriptors.IdempotencyKeyResultNeverRecorded, operationLocation, [operationType.Name, unrecorded]));
        }

        return valid;
    }

    /// <summary>
    /// Why the operation's declared result cannot be stored and replayed, with the fix, or <see langword="null"/> when it can.
    /// </summary>
    private static string? GetResultRefusal(Func<string, INamedTypeSymbol?> findType, INamedTypeSymbol operationType)
    {
        if (OperationResultContractHelper.GetDeclaredOperationResultType(operationType) is not { } declared)
        {
            return null;
        }

        var operationResultType = findType("Blueprint.OperationResult");
        var expandableType = findType("Blueprint.Model.Expandable`1");
        var members = OperationResultContractHelper.TryGetResultsUnionMembers(declared, out var unionMembers)
            ? unionMembers
            : [declared];

        string? contentTypeName = null;

        foreach (var member in members)
        {
            if (GetUnstorableKind(member) is { } kind)
            {
                return $"is {kind}. Remove [IdempotencyKey], or declare a result with JSON content";
            }

            if (GetContentType(member, operationResultType) is not { } content)
            {
                continue;
            }

            var name = content.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            // A record holds the content as its run-time type wrote it and a replay reads it back as the declared one, which
            // cannot be made from an abstract class or an interface. A collection interface is read back as a list.
            if (content.IsAbstract
                && content.TypeKind is TypeKind.Class or TypeKind.Interface
                && !IsCollection(content))
            {
                return $"has content, '{content.Name}', that is an abstract class or an interface, which a replay cannot read back. Remove [IdempotencyKey], or declare the concrete content type";
            }

            if (contentTypeName is not null && contentTypeName != name)
            {
                return "is a Results<> union of more than one content type, which a replay cannot read back as one. Remove [IdempotencyKey], or give the union members one content type";
            }

            contentTypeName = name;

            if (expandableType is not null
                && content is INamedTypeSymbol namedContent
                && ResourceExpansionModule.HasExpandableProperty(namedContent, expandableType))
            {
                return $"has content, '{content.Name}', with Expandable<T> properties, which a replay would answer unexpanded. Remove [IdempotencyKey], or return content with none";
            }
        }

        // A replay answers with what was stored, never with the resource loaded again: a later change would answer the repeat
        // with something the first request never returned. A self query loads its data after the save, so the data cannot
        // be in the record that save writes. A query's pipeline runs no self query, but such an event is still never recorded,
        // so it is refused there too rather than accepting a key that replays nothing.
        if (ResourceEventSelfQueryModule.HasSelfQueryResult(operationType))
        {
            return "is a resource event whose data a self query loads after the save (a DeferredResourceEventResult<T>, or a "
                + "ResourceEvent), so its data cannot be stored with the record, and a replay would have to load the resource "
                + "again. Remove [IdempotencyKey], or return a ResourceEventResult<T> with its data";
        }

        return null;
    }

    /// <summary>
    /// What a result of this type is, when its answer cannot be stored: a file or stream, plain text, a proxied response, or a
    /// resource event with no declared resource type, whose data a replay could not read back as one (#213). A resource event
    /// of a declared resource type is stored: its event, without its <c>SecureData</c>, and its data.
    /// </summary>
    private static string? GetUnstorableKind(ITypeSymbol resultType)
    {
        for (var current = resultType as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            // A resource event of a declared resource type is replayable, its data read back as that type.
            if (IsTypedResourceEvent(current))
            {
                return null;
            }

            if (current.IsInNamespace("Blueprint", "Runtime", "Exec"))
            {
                switch (current.Name)
                {
                    case "FileStreamResult":
                        return "a file or stream, which has no content to store";
                    case "PlainTextResult":
                        return "plain text, which has no JSON content to store";
                    case "ResourceEventResult":
                        return "a resource event with no declared resource type, whose data a replay cannot read back. Declare ResourceEventResult<T>";
                }
            }
            else if (current.IsInNamespace("Blueprint", "Http"))
            {
                switch (current.Name)
                {
                    case "ProxyResult":
                        return "a proxied downstream response, which has no content to store";
                    case "ResourceEvent":
                        return "a resource event with no declared resource type, whose data a replay cannot read back. Declare ResourceEvent<T>, or one of ResourceCreated<T>, ResourceUpdated<T> and ResourceDeleted<T>";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// What the operation's declared result, or a member of its <c>Results&lt;&gt;</c> union, is when the record step stores
    /// nothing for it, so a repeat with the same key runs again: a redirect, or an <c>HttpResult</c> (other than the plain
    /// text and proxied results BPP012 refuses), which writes its own response. <see langword="null"/> when there is none.
    /// A declared key on one is a BPP013 warning, as it shipped accepted; the app-wide key skips it.
    /// </summary>
    private static string? GetUnrecordedResult(INamedTypeSymbol operationType)
    {
        if (OperationResultContractHelper.GetDeclaredOperationResultType(operationType) is not { } declared)
        {
            return null;
        }

        var members = OperationResultContractHelper.TryGetResultsUnionMembers(declared, out var unionMembers)
            ? unionMembers
            : [declared];

        foreach (var member in members)
        {
            for (var current = member as INamedTypeSymbol; current is not null; current = current.BaseType)
            {
                if (current.Name == "RedirectResult" && current.IsInNamespace("Blueprint", "Runtime", "Http"))
                {
                    return "is a redirect";
                }

                if (current.Name == "HttpResult" && current.IsInNamespace("Blueprint", "Http"))
                {
                    return "is an HTTP result, which writes its own response";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the type is a resource event of a declared resource type: <c>ResourceEventResult&lt;T&gt;</c>,
    /// <c>DeferredResourceEventResult&lt;T&gt;</c> or <c>ResourceEvent&lt;T&gt;</c>, whose <c>T</c> a replay reads its data back as.
    /// </summary>
    private static bool IsTypedResourceEvent(INamedTypeSymbol type)
    {
        return type is { IsGenericType: true, TypeArguments.Length: 1 }
            && ((type.Name is "ResourceEventResult" or "DeferredResourceEventResult" && type.IsInNamespace("Blueprint", "Runtime", "Exec"))
                || (type.Name == "ResourceEvent" && type.IsInNamespace("Blueprint", "Http")));
    }

    private static bool IsCollection(ITypeSymbol type)
    {
        static bool IsEnumerable(ITypeSymbol t)
        {
            return t is { Name: "IEnumerable" } && t.IsInNamespace("System", "Collections");
        }

        return (type.TypeKind == TypeKind.Interface && type.AllInterfaces.Any(static i => IsEnumerable(i)))
            || type.SpecialType == SpecialType.System_Collections_IEnumerable;
    }

    /// <summary>
    /// The member of the name that <c>operation.Name</c> reaches: the one the most derived type declares, or <see langword="null"/>.
    /// </summary>
    private static ISymbol? FindNearestMember(INamedTypeSymbol operationType, string name)
    {
        for (var current = operationType; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(name).FirstOrDefault(static m => !m.IsStatic) is { } member)
            {
                return member;
            }
        }

        return null;
    }

    private static bool HasAttribute(INamedTypeSymbol operationType, string name, params string[] namespaceParts)
    {
        return operationType.GetAttributes().Any(attribute =>
            attribute.AttributeClass is { } attributeClass
            && attributeClass.Name == name
            && (namespaceParts.Length == 2
                ? attributeClass.IsInNamespace(namespaceParts[0], namespaceParts[1])
                : attributeClass.IsInNamespace(namespaceParts[0], namespaceParts[1], namespaceParts[2])));
    }

    /// <summary>
    /// Every <c>[IdempotencyKey]</c> property of the operation, its own and its bases', nearest first.
    /// </summary>
    private static List<IPropertySymbol> FindIdempotencyKeyProperties(INamedTypeSymbol operationType)
    {
        var properties = new List<IPropertySymbol>();

        for (var current = operationType; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { IsStatic: false } property && IsIdempotencyKey(property))
                {
                    properties.Add(property);
                }
            }
        }

        return properties;
    }

    /// <summary>
    /// The <c>RetainForHours</c> the property's <c>[IdempotencyKey]</c> sets, or <see langword="null"/> when it leaves it unset.
    /// </summary>
    private static int? GetRetainForHours(IPropertySymbol property)
    {
        var attribute = property.GetAttributes().FirstOrDefault(static attribute =>
            attribute.AttributeClass is { Name: "IdempotencyKeyAttribute" } attributeClass
            && attributeClass.IsInNamespace("Blueprint", "Idempotency"));

        if (attribute is null)
        {
            return null;
        }

        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "RetainForHours" && argument.Value.Value is int hours)
            {
                return hours;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the operation's OpenAPI description has an idempotency key: a key it stores, one it only forwards
    /// (<c>[IdempotencyKey(Forwarded = true)]</c>), or one an <c>[Expose&lt;TInner&gt;]</c> gateway is given from its inner
    /// operation. Each answers, or passes back, the 400 for a missing or invalid key and the 422 for a reused one.
    /// </summary>
    /// <param name="operationType">The operation type.</param>
    /// <returns>Whether it has one.</returns>
    internal static bool HasDocumentedIdempotencyKey(INamedTypeSymbol operationType)
    {
        return OperationPropertyModelBuilder.GetMembersWithContributed(operationType)
            .Any(static member => member is IPropertySymbol { IsStatic: false } property && FindKeyAttribute(property) is not null);
    }

    /// <summary>
    /// The name of the key the operation forwards, its own marked <c>Forwarded</c> or one an <c>[Expose&lt;TInner&gt;]</c> inner
    /// operation gives it, or <see langword="null"/> when it has none it can read as a string.
    /// </summary>
    private static string? FindForwardedKeyName(INamedTypeSymbol operationType)
    {
        return OperationPropertyModelBuilder.GetMembersWithContributed(operationType)
            .OfType<IPropertySymbol>()
            .FirstOrDefault(static property => !property.IsStatic
                && property.GetMethod is not null
                && IsKeyType(property.Type)
                && FindKeyAttribute(property) is not null)?.Name;
    }

    /// <summary>
    /// The operation's forwarded key property of a type other than <c>IdempotencyKey?</c>, which BPP011 refuses as it
    /// refuses a stored one, or <see langword="null"/> when it has none.
    /// </summary>
    private static IPropertySymbol? FindWrongTypedForwardedKey(INamedTypeSymbol operationType)
    {
        return OperationPropertyModelBuilder.GetMembersWithContributed(operationType)
            .OfType<IPropertySymbol>()
            .FirstOrDefault(static property => !property.IsStatic
                && !IsKeyType(property.Type)
                && FindKeyAttribute(property) is not null);
    }

    /// <summary>
    /// Why the operation's forwarded key property is refused, a type other than <c>IdempotencyKey?</c> or lengths of
    /// its own, or <see langword="null"/> when it has no such property.
    /// </summary>
    private static string? DescribeRefusedForwardedKey(INamedTypeSymbol operationType)
    {
        if (FindWrongTypedForwardedKey(operationType) is { } wrongTyped)
        {
            return DescribeWrongKeyType(wrongTyped);
        }

        return OperationPropertyModelBuilder.GetMembersWithContributed(operationType)
            .OfType<IPropertySymbol>()
            .Where(static property => !property.IsStatic && FindKeyAttribute(property) is not null)
            .Select(DescribeOwnLengths)
            .FirstOrDefault(static description => description is not null);
    }

    /// <summary>
    /// Why a key property's <c>[StringLength]</c>, <c>[MaxLength]</c> or <c>[MinLength]</c> is refused, for BPP011, or
    /// <see langword="null"/> when it has none. A key's lengths are <c>IdempotencyKey</c>'s own, so a length attribute
    /// would either repeat them or document lengths the key never had.
    /// </summary>
    private static string? DescribeOwnLengths(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            var name = ValidationSymbolHelpers.IsStringLengthAttribute(attribute.AttributeClass) ? "StringLength"
                : ValidationSymbolHelpers.IsMaxLengthAttribute(attribute.AttributeClass) ? "MaxLength"
                : ValidationSymbolHelpers.IsMinLengthAttribute(attribute.AttributeClass) ? "MinLength"
                : null;

            if (name is not null)
            {
                return $"'{property.Name}' has [{name}], but a key's lengths are IdempotencyKey's own, 1 to {IdempotencyKeyMaxLength} characters; remove [{name}]";
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the type is Blueprint's <c>IdempotencyKey</c> value type, or a <c>Nullable</c> of it (#250).
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>Whether it is an <c>IdempotencyKey</c>.</returns>
    internal static bool IsIdempotencyKeyType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        return type is { Name: "IdempotencyKey", TypeKind: TypeKind.Struct } && type.IsInNamespace("Blueprint", "Idempotency");
    }

    /// <summary>
    /// Whether a key property may be of the type: an <c>IdempotencyKey?</c> only (#250). A non-nullable
    /// <c>IdempotencyKey</c> is not one, as a request without a key would leave it with no value, and nor is a
    /// <see cref="string"/>, which a key was before the type.
    /// </summary>
    private static bool IsKeyType(ITypeSymbol type)
    {
        return type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && IsIdempotencyKeyType(type);
    }

    /// <summary>
    /// Why a key property's type is not <c>IdempotencyKey?</c>, for BPP011.
    /// </summary>
    private static string DescribeWrongKeyType(IPropertySymbol property)
    {
        // A request without a key leaves a non-nullable IdempotencyKey default(IdempotencyKey), which has no value.
        return IsIdempotencyKeyType(property.Type)
            ? $"'{property.Name}' is an IdempotencyKey, which a request without a key would leave as default(IdempotencyKey), with no value; declare it IdempotencyKey?"
            : $"'{property.Name}' is a {property.Type.ToDisplayString()}, and the key must be an IdempotencyKey?; declare it IdempotencyKey?";
    }

    /// <summary>
    /// Whether the operation's key, stored, forwarded or given it by an <c>[Expose&lt;TInner&gt;]</c> inner operation, is marked
    /// <c>[IdempotencyKey(Required = true)]</c>.
    /// </summary>
    private static bool HasRequiredIdempotencyKey(INamedTypeSymbol operationType)
    {
        return OperationPropertyModelBuilder.GetMembersWithContributed(operationType)
            .Any(static member => member is IPropertySymbol { IsStatic: false } property
                && FindKeyAttribute(property) is { } attribute
                && attribute.NamedArguments.Any(static argument => argument is { Key: "Required", Value.Value: true }));
    }

    /// <summary>
    /// Whether the property is a key the operation stores: an <c>[IdempotencyKey]</c> that is not <c>Forwarded</c>.
    /// </summary>
    private static bool IsIdempotencyKey(IPropertySymbol property)
    {
        return FindKeyAttribute(property) is { } attribute
            && !attribute.NamedArguments.Any(static argument => argument is { Key: "Forwarded", Value.Value: true });
    }

    /// <summary>
    /// The binding a key property declares that is not the <c>Idempotency-Key</c> header, as it is written, or
    /// <see langword="null"/> when it declares none or <c>[FromHeader("Idempotency-Key")]</c>.
    /// </summary>
    private static string? GetForeignBinding(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "FromRouteAttribute" or "FromQueryAttribute" or "FromBodyAttribute" or "FromHeaderAttribute" or "FromCookieAttribute" or "FromAuthContextAttribute" } attributeClass
                || !attributeClass.IsInNamespace("Blueprint", "Model", "Attributes"))
            {
                continue;
            }

            if (attributeClass.Name == "FromHeaderAttribute"
                && attribute.ConstructorArguments is [{ Value: string header }]
                && string.Equals(header, PropertyOwnershipModule.IdempotencyKeyHeaderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return "[" + attributeClass.Name.Substring(0, attributeClass.Name.Length - "Attribute".Length) + "]";
        }

        return null;
    }

    /// <summary>
    /// The properties an operation binds the <c>Idempotency-Key</c> header to with <c>[FromHeader]</c>, without
    /// <c>[IdempotencyKey]</c>, empty when it binds none. Read from the operation's effective properties, so a base's
    /// header-bound property that a derived one hides with <c>new</c> is not taken for the derived one.
    /// </summary>
    private static IPropertySymbol[] FindIdempotencyKeyHeaderProperties(INamedTypeSymbol operationType)
    {
        return OperationPropertyModelBuilder.GetProperties(operationType)
            .Select(static property => property.Member)
            .Where(static property => property.GetAttributes().Any(static attribute =>
                attribute.AttributeClass is { Name: "FromHeaderAttribute" } attributeClass
                && attributeClass.IsInNamespace("Blueprint", "Model", "Attributes")
                && attribute.ConstructorArguments is [{ Value: string header }]
                && string.Equals(header, PropertyOwnershipModule.IdempotencyKeyHeaderName, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    private static AttributeData? FindKeyAttribute(IPropertySymbol property)
    {
        return property.GetAttributes().FirstOrDefault(static attribute =>
            attribute.AttributeClass is { Name: "IdempotencyKeyAttribute" } attributeClass
            && attributeClass.IsInNamespace("Blueprint", "Idempotency"));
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
            if ((current is { IsGenericType: true, TypeArguments.Length: 1, Name: "OkResult" or "CreatedResult" or "AcceptedResult" }
                    && current.IsInNamespace("Blueprint", "Runtime", "Exec"))
                || IsTypedResourceEvent(current))
            {
                return current.TypeArguments[0];
            }
        }

        return null;
    }

    private static void RenderReplay(PipelineRenderContext context, string comment, string requestExpression, string contentTypeName, bool makesLinks)
    {
        context.WriteBlankLine();
        context.WriteStatement(comment);
        context.WriteStatement($"var idempotentRequest = {requestExpression};");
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
