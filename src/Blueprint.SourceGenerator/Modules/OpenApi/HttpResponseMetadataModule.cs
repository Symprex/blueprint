using System.Collections.Immutable;
using Blueprint.SourceGenerator.Emit;
using Blueprint.SourceGenerator.Helpers;
using Blueprint.SourceGenerator.Modules.Authentication;
using Blueprint.SourceGenerator.Modules.Authorization;
using Blueprint.SourceGenerator.Planning;
using Microsoft.CodeAnalysis;
using CSharpSymbolDisplay = Microsoft.CodeAnalysis.CSharp.SymbolDisplay;

namespace Blueprint.SourceGenerator.Modules;

/// <summary>
/// Projects HTTP-visible response metadata from descriptor outcomes so later OpenAPI/documentation slices can reuse the
/// same compile-time contract instead of rediscovering status behavior from runtime executors.
/// </summary>
public sealed class HttpResponseMetadataModule : IBlueprintSourceGeneratorModule, IDescriptorContributor
{
    private const string ValidationProblemDetailsTypeName = "Microsoft.AspNetCore.Mvc.ValidationProblemDetails";
    private const string ProblemDetailsTypeName = "Microsoft.AspNetCore.Mvc.ProblemDetails";

    // The idempotency problems, as PipelineHelpers.IdempotencyKeyInvalid and IdempotencyKeyReused define them. Written as
    // literals, as a descriptor may be generated into a contract assembly that references Blueprint.Runtime.Model alone;
    // IdempotencyKeyOpenApiTests checks that they are still the factories' own.
    private const string IdempotencyKeyInvalidTitle = "Invalid idempotency key";
    private const string IdempotencyKeyInvalidType = "idempotency_key_invalid";
    private const string IdempotencyKeyReusedTitle = "Idempotency key reused for a different request";
    private const string IdempotencyKeyReusedType = "idempotency_key_reused";
    private const string ProducesContentTypeAttributeTypeName = "Blueprint.Model.Attributes.ProducesContentTypeAttribute";
    private const string FileStreamResultTypeName = "Blueprint.Runtime.Exec.FileStreamResult";
    private const string ProxyResultTypeName = "Blueprint.Http.ProxyResult";

    /// <inheritdoc />
    public string ModuleId => nameof(HttpResponseMetadataModule);

    /// <inheritdoc />
    public BlueprintModuleCategory Category => BlueprintModuleCategory.Core;

    /// <inheritdoc />
    public string ContributorId => nameof(HttpResponseMetadataModule);

    /// <inheritdoc />
    public int Order => 70;

    /// <inheritdoc />
    public bool IsUnique => true;

    /// <inheritdoc />
    public IReadOnlyList<string> DependsOn { get; } =
    [
        nameof(FlattenedResultOutcomeModule),
        nameof(FailureOutcomesModule),
        nameof(ApiExceptionFactoryModule),
        nameof(AuthenticationModule),
        nameof(PropertyOwnershipModule),
    ];

    /// <inheritdoc />
    public void ContributeToDescriptor(DescriptorContributorContext context)
    {
        var operationType = context.GetOperationTypeSymbol();
        if (HttpHostExposureHelper.HasHttpHostExposure(operationType) == false)
        {
            return;
        }

        var responses = ApplyDeclaredContentTypes(context, GetResponses(context), operationType);
        if (responses.Length == 0)
        {
            return;
        }

        foreach (var response in responses)
        {
            context.AddMetadata(response);
        }

        context.AddRenderStep(writer => RenderDescriptor(writer, context.GetMetadata<HttpResponseMetadataRegistration>()));
    }

    /// <summary>
    /// Gives a streamed response (a <c>FileStreamResult</c> or <c>ProxyResult</c>) the media types the operation's
    /// <c>[ProducesContentType]</c> declares, as a response with a body. Without the attribute every response is unchanged.
    /// </summary>
    /// <remarks>
    /// The attribute is read from source, never constructed, so a value that is not a media type is reported here as
    /// BPOA003 and the declaration is ignored.
    /// </remarks>
    private static ImmutableArray<HttpResponseMetadataRegistration> ApplyDeclaredContentTypes(
        DescriptorContributorContext context,
        ImmutableArray<HttpResponseMetadataRegistration> responses,
        INamedTypeSymbol operationType)
    {
        var attribute = operationType.GetAttributes().FirstOrDefault(static attribute =>
            attribute.AttributeClass?.ToDisplayString() == ProducesContentTypeAttributeTypeName);

        if (attribute is null || attribute.ConstructorArguments.Length != 2)
        {
            return responses;
        }

        // A null params array (a bare null) declares a null content type as surely as a null element does.
        var additional = attribute.ConstructorArguments[1];
        IEnumerable<object?> declared = additional.Kind == TypedConstantKind.Array && !additional.IsNull
            ? [attribute.ConstructorArguments[0].Value, .. additional.Values.Select(static value => value.Value)]
            : [attribute.ConstructorArguments[0].Value, null];

        var contentTypes = ImmutableArray.CreateBuilder<string>();
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? operationType.Locations.FirstOrDefault();

        foreach (var value in declared)
        {
            if (value is not string contentType || !IsMediaType(contentType))
            {
                context.AddDiagnostic(new DiagnosticInfo(
                    HttpResponseMetadataDiagnosticDescriptors.InvalidDeclaredContentType,
                    location,
                    [operationType.Name, value as string ?? "null"]));

                return responses;
            }

            contentTypes.Add(contentType);
        }

        var streamedTypeNames = GetStreamedResultTypeNames(context, operationType);

        return responses
            .Select(response => response.ResultTypeNames.Any(streamedTypeNames.Contains)
                ? response with { HasResponseBody = true, ContentTypes = contentTypes.ToImmutable() }
                : response)
            .ToImmutableArray();
    }

    /// <summary>
    /// The names, as a response's <see cref="HttpResponseMetadataRegistration.ResultTypeNames"/> holds them, of the declared
    /// results that stream their body: a <c>FileStreamResult</c> or <c>ProxyResult</c>, or a type derived from either. Read
    /// from the symbols, because a response keeps only names and a subclass's name says nothing of its base.
    /// </summary>
    private static ImmutableHashSet<string> GetStreamedResultTypeNames(DescriptorContributorContext context, INamedTypeSymbol operationType)
    {
        var operationResultType = context.FindTypeByMetadataName("Blueprint.OperationResult");
        var fileStreamResultType = context.FindTypeByMetadataName(FileStreamResultTypeName);
        var proxyResultType = context.FindTypeByMetadataName(ProxyResultTypeName);
        var declaredContractType = OperationResultContractHelper.GetDeclaredOperationResultType(operationType);

        if (operationResultType is null || declaredContractType is null)
        {
            return [];
        }

        return OperationResultContractHelper.GetFlattenedSemanticResultTypes(declaredContractType, operationResultType)
            .Where(resultType => IsTypeOrDerivedFromOptional(resultType, fileStreamResultType) || IsTypeOrDerivedFromOptional(resultType, proxyResultType))
            .Select(static resultType => GetTypeName(resultType))
            .ToImmutableHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="value"/> is a media type: a <c>type/subtype</c> of two RFC 9110 tokens, optionally followed
    /// by <c>;</c> and its parameters, which are not checked.
    /// </summary>
    private static bool IsMediaType(string value)
    {
        var parametersStart = value.IndexOf(';');
        var essence = parametersStart < 0 ? value : value.Substring(0, parametersStart);
        var slash = essence.IndexOf('/');

        return slash > 0
               && IsToken(essence.Substring(0, slash))
               && IsToken(essence.Substring(slash + 1));

        static bool IsToken(string part)
        {
            return part.Length > 0 && part.All(static c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                || "!#$%&'*+-.^_`|~".IndexOf(c) >= 0);
        }
    }

    private static ImmutableArray<HttpResponseMetadataRegistration> GetResponses(DescriptorContributorContext context)
    {
        var responseCandidates = GetSuccessResponses(context)
            .AddRange(GetFailureResponses(context));
        if (responseCandidates.Length == 0)
        {
            return [];
        }

        return responseCandidates
            .GroupBy(static response => response.StatusCode)
            .OrderBy(static responseGroup => responseGroup.Key)
            .Select(static responseGroup => CreateGroupedResponse(responseGroup))
            .ToImmutableArray();
    }

    private static ImmutableArray<HttpResponseMetadataRegistration> GetSuccessResponses(DescriptorContributorContext context)
    {
        var operationResultType = context.FindTypeByMetadataName("Blueprint.OperationResult");
        var okResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.OkResult");
        var acceptedResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.AcceptedResult");
        var conflictResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.ConflictResult");
        var notFoundResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.NotFoundResult");
        var createdResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.CreatedResult");
        var validationFailedResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.ValidationFailedResult");
        var unhandledExceptionResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.UnhandledExceptionResult");
        var noResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.NoResultOperationResult");
        var keyOnlyResourceEventResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.KeyOnlyResourceEventResult");
        var resourceEventResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.ResourceEventResult");
        var httpNoContentResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Http.HttpNoContentResult");
        var httpAcceptedResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Http.HttpAcceptedResult");
        var plainTextResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.PlainTextResult");
        var redirectResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Http.RedirectResult");
        var fileStreamResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.FileStreamResult");
        var statusCodeResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.StatusCodeResult");
        var resourceEventType = context.FindTypeByMetadataName("Blueprint.Http.ResourceEvent");
        var httpResultType = context.FindTypeByMetadataName("Blueprint.Http.HttpResult");
        if (operationResultType is null || okResultType is null || noResultType is null)
        {
            return [];
        }

        var declaredContractType = OperationResultContractHelper.GetDeclaredOperationResultType(context.GetOperationTypeSymbol());
        if (declaredContractType is null)
        {
            return [];
        }

        var flattenedResults = OperationResultContractHelper.GetFlattenedSemanticResultTypes(declaredContractType, operationResultType);

        // When the declared contract type is a plain CLR payload (not a semantic result type and not a Results union),
        // treat it as an implicit OkResult<T> — a 200 response with the payload type as the body.
        if (flattenedResults.Length == 0 && !OperationResultContractHelper.TryGetResultsUnionMembers(declaredContractType, out _))
        {
            var bodyTypeName = GetTypeName(declaredContractType);
            return [CreateResponse(200, true, bodyTypeName, ImmutableArray.Create(bodyTypeName))];
        }

        if (flattenedResults.Length == 0)
        {
            return [];
        }

        // Resolve the HTTP method once so ResourceEvent status codes can match the runtime
        // ChangeType→StatusCode mapping (DELETE→204, PUT/PATCH→200, POST→201).
        var httpMethod = context.GetMetadata<OperationHttpMethodMetadataRegistration>()
            .Select(static r => r.HttpMethod)
            .FirstOrDefault();

        var responses = ImmutableArray.CreateBuilder<HttpResponseMetadataRegistration>(flattenedResults.Length);
        foreach (var flattenedResult in flattenedResults)
        {
            if (OperationResultContractHelper.TryGetHttpOperationResultResponseShape(flattenedResult, okResultType, acceptedResultType, conflictResultType, notFoundResultType, createdResultType, validationFailedResultType, noResultType, keyOnlyResourceEventResultType, resourceEventResultType, httpNoContentResultType, out var statusCode, out var hasResponseBody, plainTextResultType, redirectResultType, fileStreamResultType, statusCodeResultType, resourceEventType, httpResultType, httpAcceptedResultType) == false)
            {
                continue;
            }

            // ResourceEvent result types default to 201 from the type-level helper, but the runtime maps
            // ChangeType to status code based on the semantic verb. Align OpenAPI with the HTTP method
            // so DELETE operations document 204 and PUT/PATCH document 200 instead of always 201.
            if (statusCode == 201 && httpMethod is not null
                && (SymbolEqualityComparer.Default.Equals(flattenedResult, keyOnlyResourceEventResultType)
                    || IsTypeOrDerivedFromOptional(flattenedResult, resourceEventResultType)))
            {
                statusCode = AdjustResourceEventStatusCodeForHttpMethod(statusCode, httpMethod);

                // The host sends a deleted event as a 204, which carries no body (HttpOperationResultExecutor's
                // bodiless-status guard), so the document must not promise the event it would otherwise have written.
                hasResponseBody &= statusCode != 204;
            }

            responses.Add(CreateResponse(
                statusCode,
                hasResponseBody,
                GetTypeName(flattenedResult),
                GetResponseBodyTypeNames(flattenedResult, hasResponseBody, validationFailedResultType, unhandledExceptionResultType)));
        }

        return responses.ToImmutable();
    }

    private static ImmutableArray<HttpResponseMetadataRegistration> GetFailureResponses(DescriptorContributorContext context)
    {
        var okResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.OkResult");
        var acceptedResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.AcceptedResult");
        var conflictResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.ConflictResult");
        var notFoundResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.NotFoundResult");
        var createdResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.CreatedResult");
        var validationFailedResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.ValidationFailedResult");
        var noResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.NoResultOperationResult");
        var keyOnlyResourceEventResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.KeyOnlyResourceEventResult");
        var resourceEventResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.ResourceEventResult");
        var httpNoContentResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Http.HttpNoContentResult");
        var httpAcceptedResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Http.HttpAcceptedResult");
        var plainTextResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.PlainTextResult");
        var redirectResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Http.RedirectResult");
        var fileStreamResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.FileStreamResult");
        var unhandledExceptionResultType = context.FindTypeByMetadataName("Blueprint.Runtime.Exec.UnhandledExceptionResult");
        var resourceEventType = context.FindTypeByMetadataName("Blueprint.Http.ResourceEvent");
        var httpResultType = context.FindTypeByMetadataName("Blueprint.Http.HttpResult");
        if (okResultType is null || noResultType is null)
        {
            return [];
        }

        var responses = ImmutableArray.CreateBuilder<HttpResponseMetadataRegistration>();

        foreach (var failureOutcome in context.GetMetadata<FailureOutcomeRegistration>())
        {
            if (TryGetFailureResponseShape(
                    context,
                    failureOutcome.ResultTypeName,
                    okResultType,
                    acceptedResultType,
                    conflictResultType,
                    notFoundResultType,
                    createdResultType,
                    validationFailedResultType,
                    noResultType,
                    keyOnlyResourceEventResultType,
                    resourceEventResultType,
                    httpNoContentResultType,
                    unhandledExceptionResultType,
                    out var statusCode,
                    out var hasResponseBody,
                    out var bodyTypeNames,
                    plainTextResultType,
                    redirectResultType,
                    fileStreamResultType,
                    resourceEventType,
                    httpResultType,
                    httpAcceptedResultType))
            {
                responses.Add(CreateResponse(statusCode, hasResponseBody, failureOutcome.ResultTypeName, bodyTypeNames));
            }
        }

        // Binding-driven pipeline short-circuits: 400 (binding failure) and 415 (unsupported media type).
        // 400 applies when the operation has body or header/cookie bindings that can fail during population.
        // 415 applies only when body binding is present (content-type rejection before parsing).
        // All four short-circuit responses return RFC 7807 application/problem+json bodies.
        var problemDetailsBody = ImmutableArray.Create(ProblemDetailsTypeName);
        var binding = context.GetMetadata<BindingDescriptorRegistration>().FirstOrDefault();
        if (binding is not null)
        {
            if (binding.CanFailToBind)
            {
                responses.Add(CreateResponse(400, true, "Blueprint.Runtime.Exec.BindingFailureResult", problemDetailsBody));
            }

            if (binding.RejectsUnsupportedMediaType)
            {
                responses.Add(CreateResponse(415, true, "Blueprint.Runtime.Exec.UnsupportedMediaTypeResult", problemDetailsBody));
            }
        }

        // Authentication-driven short-circuit: 401 when [MustBeAuthenticated] is declared.
        if (context.GetMetadata<AuthenticationDescriptorRegistration>().Any(static r => r.RequiresIdentityCheck))
        {
            responses.Add(CreateResponse(401, true, "Blueprint.Runtime.Exec.UnauthenticatedResult", problemDetailsBody));
        }

        // Authorization-driven short-circuit: 403 when [Resource] scopes are declared.
        if (context.GetMetadata<AuthorizationDescriptorRegistration>().Any(static r => r.RequiresResourceAuthorization))
        {
            responses.Add(CreateResponse(403, true, "Blueprint.Runtime.Exec.ForbiddenResult", problemDetailsBody));
        }

        // ApiExceptionFactory fields: per-operation error status codes projected from compile-time field analysis.
        // Each unique status code produces a ProblemDetails response in the OpenAPI document.
        foreach (var factory in context.GetMetadata<ApiExceptionFactoryRegistration>())
        {
            responses.Add(CreateResponse(factory.HttpStatus, true, "Blueprint.ApiException", problemDetailsBody) with
            {
                ProblemExamples = factory.ProblemExample is { } example ? ImmutableArray.Create(example) : ImmutableArray<string>.Empty,
            });
        }

        // [IdempotencyKey] (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md): the pipeline answers a missing or invalid key with a 400 and a key reused for a
        // different request with a 422, through PipelineHelpers' own factories, so both are documented as those factories.
        // A forwarded key and an [Expose] gateway's key pass the downstream operation's 400 and 422 back, so are documented
        // the same, as the gateway is the front door a client is generated from.
        if (IdempotencyKeyModule.HasDocumentedIdempotencyKey(context.GetOperationTypeSymbol()))
        {
            responses.Add(CreateResponse(400, true, "Blueprint.ApiException", problemDetailsBody) with
            {
                ProblemExamples = ImmutableArray.Create(RenderProblemExample(IdempotencyKeyInvalidTitle, IdempotencyKeyInvalidType)),
            });
            responses.Add(CreateResponse(422, true, "Blueprint.ApiException", problemDetailsBody) with
            {
                ProblemExamples = ImmutableArray.Create(RenderProblemExample(IdempotencyKeyReusedTitle, IdempotencyKeyReusedType)),
            });
        }

        return responses.ToImmutable();

        static string RenderProblemExample(string title, string type)
        {
            return $"new global::Blueprint.Model.OperationProblemExample({CSharpSymbolDisplay.FormatLiteral(title, quote: true)}, {CSharpSymbolDisplay.FormatLiteral(type, quote: true)})";
        }
    }

    private static bool TryGetFailureResponseShape(
        DescriptorContributorContext context,
        string resultTypeName,
        INamedTypeSymbol okResultType,
        INamedTypeSymbol? acceptedResultType,
        INamedTypeSymbol? conflictResultType,
        INamedTypeSymbol? notFoundResultType,
        INamedTypeSymbol? createdResultType,
        INamedTypeSymbol? validationFailedResultType,
        INamedTypeSymbol noResultType,
        INamedTypeSymbol? keyOnlyResourceEventResultType,
        INamedTypeSymbol? resourceEventResultType,
        INamedTypeSymbol? httpNoContentResultType,
        INamedTypeSymbol? unhandledExceptionResultType,
        out int statusCode,
        out bool hasResponseBody,
        out ImmutableArray<string> bodyTypeNames,
        INamedTypeSymbol? plainTextResultType = null,
        INamedTypeSymbol? redirectResultType = null,
        INamedTypeSymbol? fileStreamResultType = null,
        INamedTypeSymbol? resourceEventType = null,
        INamedTypeSymbol? httpResultType = null,
        INamedTypeSymbol? httpAcceptedResultType = null)
    {
        var resultType = context.FindTypeByMetadataName(resultTypeName);
        if (resultType is not null
            && OperationResultContractHelper.TryGetHttpOperationResultResponseShape(resultType, okResultType, acceptedResultType, conflictResultType, notFoundResultType, createdResultType, validationFailedResultType, noResultType, keyOnlyResourceEventResultType, resourceEventResultType, httpNoContentResultType, out statusCode, out hasResponseBody, plainTextResultType, redirectResultType, fileStreamResultType, resourceEventType: resourceEventType, httpResultType: httpResultType, httpAcceptedResultType: httpAcceptedResultType))
        {
            bodyTypeNames = GetResponseBodyTypeNames(resultType, hasResponseBody, validationFailedResultType, unhandledExceptionResultType);
            return true;
        }

        if (unhandledExceptionResultType is not null
            && SymbolEqualityComparer.Default.Equals(resultType, unhandledExceptionResultType))
        {
            statusCode = 500;
            hasResponseBody = true;
            bodyTypeNames = ImmutableArray.Create(ProblemDetailsTypeName);
            return true;
        }

        if (string.Equals(resultTypeName, "Blueprint.Runtime.Exec.UnhandledExceptionResult", StringComparison.Ordinal))
        {
            statusCode = 500;
            hasResponseBody = true;
            bodyTypeNames = ImmutableArray.Create(ProblemDetailsTypeName);
            return true;
        }

        statusCode = default;
        hasResponseBody = default;
        bodyTypeNames = default;
        return false;
    }

    private static HttpResponseMetadataRegistration CreateResponse(
        int statusCode,
        bool hasResponseBody,
        string resultTypeName,
        ImmutableArray<string> bodyTypeNames)
    {
        return new HttpResponseMetadataRegistration(
            statusCode,
            hasResponseBody,
            ImmutableArray.Create(resultTypeName),
            bodyTypeNames);
    }

    /// <summary>
    /// Returns the CLR type name for OpenAPI body-type registration. Generic collection types
    /// (<c>List&lt;T&gt;</c>, <c>IList&lt;T&gt;</c>, <c>IEnumerable&lt;T&gt;</c>, etc.) are normalized to
    /// <c>ElementType[]</c> so the runtime OpenAPI schema renderer can resolve them via its existing
    /// array-suffix handling rather than requiring a CLR <c>FullName</c> ↔ Roslyn display-string bridge.
    /// </summary>
    private static string GetTypeName(ITypeSymbol typeSymbol)
    {
        // Arrays already produce "Element[]" from ToDisplayString — handle them naturally.
        if (typeSymbol is IArrayTypeSymbol arrayType)
        {
            return GetTypeName(arrayType.ElementType) + "[]";
        }

        // Normalize generic collection interfaces and concrete List<T> to "Element[]".
        if (typeSymbol is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } namedType
            && IsCollectionType(namedType))
        {
            return GetTypeName(namedType.TypeArguments[0]) + "[]";
        }

        return typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <c>true</c> when the type is a well-known single-element generic collection that should
    /// be represented as an array in the OpenAPI body-type contract.
    /// </summary>
    private static bool IsCollectionType(INamedTypeSymbol type)
    {
        var isGenericCollections = type.IsInNamespace("System", "Collections", "Generic");
        var isImmutableCollections = !isGenericCollections && type.IsInNamespace("System", "Collections", "Immutable");

        if (!isGenericCollections && !isImmutableCollections)
        {
            return false;
        }

        return type.Name is "List" or "IList" or "IReadOnlyList"
            or "ICollection" or "IReadOnlyCollection"
            or "IEnumerable"
            or "ImmutableArray" or "ImmutableList";
    }

    private static ImmutableArray<string> GetResponseBodyTypeNames(
        ITypeSymbol resultType,
        bool hasResponseBody,
        INamedTypeSymbol? validationFailedResultType,
        INamedTypeSymbol? unhandledExceptionResultType)
    {
        if (hasResponseBody == false)
        {
            return [];
        }

        if (IsTypeOrDerivedFromOptional(resultType, validationFailedResultType)
            || string.Equals(GetTypeName(resultType), "Blueprint.Runtime.Exec.ValidationFailedResult", StringComparison.Ordinal))
        {
            return ImmutableArray.Create(ValidationProblemDetailsTypeName);
        }

        if (IsTypeOrDerivedFromOptional(resultType, unhandledExceptionResultType)
            || string.Equals(GetTypeName(resultType), "Blueprint.Runtime.Exec.UnhandledExceptionResult", StringComparison.Ordinal))
        {
            return ImmutableArray.Create(ProblemDetailsTypeName);
        }

        var bodyType = GetTypedResultBodyType(resultType);
        return bodyType is null
            ? []
            : ImmutableArray.Create(GetTypeName(bodyType));
    }

    private static ITypeSymbol? GetTypedResultBodyType(ITypeSymbol resultType)
    {
        for (var current = resultType as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType == false || current.TypeArguments.Length != 1)
            {
                continue;
            }

            if (current.Name is "OkResult" or "AcceptedResult" or "ConflictResult" or "NotFoundResult" or "CreatedResult" or "ResourceEventResult"
                && current.IsInNamespace("Blueprint", "Runtime", "Exec"))
            {
                return current.TypeArguments[0];
            }

            // Legacy Blueprint.Http.ResourceEvent<T> carries Data as the resource body
            if (current.Name == "ResourceEvent"
                && current.IsInNamespace("Blueprint", "Http"))
            {
                return current.TypeArguments[0];
            }
        }

        return null;
    }

    private static bool IsTypeOrDerivedFromOptional(ITypeSymbol candidateType, INamedTypeSymbol? baseType)
    {
        return baseType is not null && OperationResultContractHelper.IsTypeOrDerivedFrom(candidateType, baseType);
    }

    /// <summary>
    /// Maps the default <c>201 Created</c> status code to the correct runtime status based on the
    /// HTTP method. The runtime's <c>MapChangeTypeToStatusCode</c> produces 204 for <c>ChangeType.Deleted</c>
    /// and 200 for <c>ChangeType.Updated</c>; by convention DELETE → Deleted and PUT/PATCH → Updated.
    /// A deleted event is sent as a 204 whether or not the event carries content, so a DELETE is documented as one.
    /// </summary>
    private static int AdjustResourceEventStatusCodeForHttpMethod(int defaultStatusCode, string httpMethod)
    {
        return httpMethod switch
        {
            "DELETE" => 204,
            "PUT" or "PATCH" => 200,
            _ => defaultStatusCode,
        };
    }

    private static HttpResponseMetadataRegistration CreateGroupedResponse(IGrouping<int, HttpResponseMetadataRegistration> responseGroup)
    {
        // Same-status mixed body shapes are already diagnosed for declared HTTP unions, and current failure families are
        // body-bearing. Conservatively keep a body when any contributing response has one until a later OpenAPI
        // discriminator slice needs a richer same-status representation.
        return new HttpResponseMetadataRegistration(
            responseGroup.Key,
            responseGroup.Any(static response => response.HasResponseBody),
            responseGroup
                .SelectMany(static response => response.ResultTypeNames)
                .Distinct(StringComparer.Ordinal)
                .ToImmutableArray(),
            responseGroup
                .SelectMany(static response => response.BodyTypeNames)
                .Distinct(StringComparer.Ordinal)
                .ToImmutableArray(),
            responseGroup
                .SelectMany(static response => response.ProblemExamples.IsDefault ? ImmutableArray<string>.Empty : response.ProblemExamples)
                .Distinct(StringComparer.Ordinal)
                .ToImmutableArray());
    }

    private static void RenderDescriptor(ICodeWriter codeWriter, IEnumerable<HttpResponseMetadataRegistration> responses)
    {
        var responseList = responses as IReadOnlyList<HttpResponseMetadataRegistration>
            ?? responses.ToArray();

        if (responseList.Count == 0)
        {
            return;
        }

        // Failures-only: emit the matching shared well-known instance to avoid per-descriptor allocation
        if (TryGetFailuresOnlyConstantName(responseList, out var featureDataConstantName))
        {
            codeWriter.AppendLine(
                $"this.SetFeatureData(global::Blueprint.Model.WellKnownFeatureData.{featureDataConstantName});");
            return;
        }

        // Trailing pipeline failures: compose success/declared entries inline + AddRange the shared failure array
        if (TryGetTrailingFailureTailInfo(responseList, out var tailLength, out var tailConstantName))
        {
            var leadEntries = responseList
                .Take(responseList.Count - tailLength)
                .Select(static response =>
                    RenderResponse(response))
                .ToArray();

            codeWriter.AppendLine(
                "this.SetFeatureData(new global::Blueprint.Model.OperationHttpResponseMetadataFeatureData("
                + $"global::System.Collections.Immutable.ImmutableArray.Create({string.Join(", ", leadEntries)})"
                + $".AddRange(global::Blueprint.Model.WellKnownFeatureData.{tailConstantName})));");
            return;
        }

        // Fallback: emit all responses inline
        var renderedResponses = responseList
            .Select(static response =>
                RenderResponse(response))
            .ToArray();

        codeWriter.AppendLine(
            "this.SetFeatureData(new global::Blueprint.Model.OperationHttpResponseMetadataFeatureData(global::System.Collections.Immutable.ImmutableArray.Create("
            + string.Join(", ", renderedResponses)
            + ")));");
    }

    /// <summary>
    /// Checks if the response set exactly matches one of the known failures-only patterns and returns
    /// the corresponding <c>WellKnownFeatureData</c> field name when it does.
    /// </summary>
    private static bool TryGetFailuresOnlyConstantName(IReadOnlyList<HttpResponseMetadataRegistration> responses, out string constantName)
    {
        // [422, 500] → DefaultFailureResponsesFeatureData
        if (responses.Count == 2
            && IsDefaultValidationFailureEntry(responses[0])
            && IsDefaultUnhandledExceptionEntry(responses[1]))
        {
            constantName = "DefaultFailureResponsesFeatureData";
            return true;
        }

        // [400, 415, 422, 500] → BodyBindingFailureResponsesFeatureData
        if (responses.Count == 4
            && IsBindingFailureEntry(responses[0])
            && IsUnsupportedMediaTypeEntry(responses[1])
            && IsDefaultValidationFailureEntry(responses[2])
            && IsDefaultUnhandledExceptionEntry(responses[3]))
        {
            constantName = "BodyBindingFailureResponsesFeatureData";
            return true;
        }

        // [401, 422, 500] → AuthenticatedFailureResponsesFeatureData
        if (responses.Count == 3
            && IsUnauthenticatedEntry(responses[0])
            && IsDefaultValidationFailureEntry(responses[1])
            && IsDefaultUnhandledExceptionEntry(responses[2]))
        {
            constantName = "AuthenticatedFailureResponsesFeatureData";
            return true;
        }

        // [400, 401, 415, 422, 500] → AuthenticatedBodyBindingFailureResponsesFeatureData
        if (responses.Count == 5
            && IsBindingFailureEntry(responses[0])
            && IsUnauthenticatedEntry(responses[1])
            && IsUnsupportedMediaTypeEntry(responses[2])
            && IsDefaultValidationFailureEntry(responses[3])
            && IsDefaultUnhandledExceptionEntry(responses[4]))
        {
            constantName = "AuthenticatedBodyBindingFailureResponsesFeatureData";
            return true;
        }

        // [401, 403, 422, 500] → AuthorizedFailureResponsesFeatureData
        if (responses.Count == 4
            && IsUnauthenticatedEntry(responses[0])
            && IsForbiddenEntry(responses[1])
            && IsDefaultValidationFailureEntry(responses[2])
            && IsDefaultUnhandledExceptionEntry(responses[3]))
        {
            constantName = "AuthorizedFailureResponsesFeatureData";
            return true;
        }

        // [400, 401, 403, 415, 422, 500] → AuthorizedBodyBindingFailureResponsesFeatureData
        if (responses.Count == 6
            && IsBindingFailureEntry(responses[0])
            && IsUnauthenticatedEntry(responses[1])
            && IsForbiddenEntry(responses[2])
            && IsUnsupportedMediaTypeEntry(responses[3])
            && IsDefaultValidationFailureEntry(responses[4])
            && IsDefaultUnhandledExceptionEntry(responses[5]))
        {
            constantName = "AuthorizedBodyBindingFailureResponsesFeatureData";
            return true;
        }

        constantName = string.Empty;
        return false;
    }

    /// <summary>
    /// Checks if the response set ends with one of the known pipeline-failure tail patterns and returns the
    /// tail length and the corresponding <c>WellKnownFeatureData</c> array field name when it does.
    /// </summary>
    private static bool TryGetTrailingFailureTailInfo(
        IReadOnlyList<HttpResponseMetadataRegistration> responses,
        out int tailLength,
        out string tailConstantName)
    {
        // Try longest tail first: [400, 401, 403, 415, 422, 500]
        if (responses.Count >= 7
            && IsBindingFailureEntry(responses[responses.Count - 6])
            && IsUnauthenticatedEntry(responses[responses.Count - 5])
            && IsForbiddenEntry(responses[responses.Count - 4])
            && IsUnsupportedMediaTypeEntry(responses[responses.Count - 3])
            && IsDefaultValidationFailureEntry(responses[responses.Count - 2])
            && IsDefaultUnhandledExceptionEntry(responses[responses.Count - 1]))
        {
            tailLength = 6;
            tailConstantName = "AuthorizedBodyBindingFailureResponses";
            return true;
        }

        // Try [400, 401, 415, 422, 500]
        if (responses.Count >= 6
            && IsBindingFailureEntry(responses[responses.Count - 5])
            && IsUnauthenticatedEntry(responses[responses.Count - 4])
            && IsUnsupportedMediaTypeEntry(responses[responses.Count - 3])
            && IsDefaultValidationFailureEntry(responses[responses.Count - 2])
            && IsDefaultUnhandledExceptionEntry(responses[responses.Count - 1]))
        {
            tailLength = 5;
            tailConstantName = "AuthenticatedBodyBindingFailureResponses";
            return true;
        }

        // Try [401, 403, 422, 500]
        if (responses.Count >= 5
            && IsUnauthenticatedEntry(responses[responses.Count - 4])
            && IsForbiddenEntry(responses[responses.Count - 3])
            && IsDefaultValidationFailureEntry(responses[responses.Count - 2])
            && IsDefaultUnhandledExceptionEntry(responses[responses.Count - 1]))
        {
            tailLength = 4;
            tailConstantName = "AuthorizedFailureResponses";
            return true;
        }

        // Try [400, 415, 422, 500]
        if (responses.Count >= 5
            && IsBindingFailureEntry(responses[responses.Count - 4])
            && IsUnsupportedMediaTypeEntry(responses[responses.Count - 3])
            && IsDefaultValidationFailureEntry(responses[responses.Count - 2])
            && IsDefaultUnhandledExceptionEntry(responses[responses.Count - 1]))
        {
            tailLength = 4;
            tailConstantName = "BodyBindingFailureResponses";
            return true;
        }

        // Try [401, 422, 500]
        if (responses.Count >= 4
            && IsUnauthenticatedEntry(responses[responses.Count - 3])
            && IsDefaultValidationFailureEntry(responses[responses.Count - 2])
            && IsDefaultUnhandledExceptionEntry(responses[responses.Count - 1]))
        {
            tailLength = 3;
            tailConstantName = "AuthenticatedFailureResponses";
            return true;
        }

        // Try shortest tail: [422, 500]
        if (responses.Count >= 3
            && IsDefaultValidationFailureEntry(responses[responses.Count - 2])
            && IsDefaultUnhandledExceptionEntry(responses[responses.Count - 1]))
        {
            tailLength = 2;
            tailConstantName = "CommonFailureResponses";
            return true;
        }

        tailLength = 0;
        tailConstantName = string.Empty;
        return false;
    }

    private static bool IsDefaultValidationFailureEntry(HttpResponseMetadataRegistration response)
    {
        return response.StatusCode == 422
            && response.HasResponseBody
            && response.ResultTypeNames.Length == 1
            && response.ResultTypeNames[0] == "Blueprint.Runtime.Exec.ValidationFailedResult"
            && response.BodyTypeNames.Length == 1
            && response.BodyTypeNames[0] == ValidationProblemDetailsTypeName;
    }

    private static bool IsDefaultUnhandledExceptionEntry(HttpResponseMetadataRegistration response)
    {
        return response.StatusCode == 500
            && response.HasResponseBody
            && response.ResultTypeNames.Length == 1
            && response.ResultTypeNames[0] == "Blueprint.Runtime.Exec.UnhandledExceptionResult"
            && response.BodyTypeNames.Length == 1
            && response.BodyTypeNames[0] == ProblemDetailsTypeName;
    }

    private static bool IsBindingFailureEntry(HttpResponseMetadataRegistration response)
    {
        return response.StatusCode == 400
            && response.HasResponseBody
            && response.ResultTypeNames.Length == 1
            && response.ResultTypeNames[0] == "Blueprint.Runtime.Exec.BindingFailureResult"
            && response.BodyTypeNames.Length == 1
            && response.BodyTypeNames[0] == ProblemDetailsTypeName;
    }

    private static bool IsUnauthenticatedEntry(HttpResponseMetadataRegistration response)
    {
        return response.StatusCode == 401
            && response.HasResponseBody
            && response.ResultTypeNames.Length == 1
            && response.ResultTypeNames[0] == "Blueprint.Runtime.Exec.UnauthenticatedResult"
            && response.BodyTypeNames.Length == 1
            && response.BodyTypeNames[0] == ProblemDetailsTypeName;
    }

    private static bool IsUnsupportedMediaTypeEntry(HttpResponseMetadataRegistration response)
    {
        return response.StatusCode == 415
            && response.HasResponseBody
            && response.ResultTypeNames.Length == 1
            && response.ResultTypeNames[0] == "Blueprint.Runtime.Exec.UnsupportedMediaTypeResult"
            && response.BodyTypeNames.Length == 1
            && response.BodyTypeNames[0] == ProblemDetailsTypeName;
    }

    private static bool IsForbiddenEntry(HttpResponseMetadataRegistration response)
    {
        return response.StatusCode == 403
            && response.HasResponseBody
            && response.ResultTypeNames.Length == 1
            && response.ResultTypeNames[0] == "Blueprint.Runtime.Exec.ForbiddenResult"
            && response.BodyTypeNames.Length == 1
            && response.BodyTypeNames[0] == ProblemDetailsTypeName;
    }

    private static string RenderStringLiteral(string value)
    {
        return CSharpSymbolDisplay.FormatLiteral(value, quote: true);
    }

    /// <summary>
    /// Renders one <c>OperationHttpResponseMetadata</c> construction. A response with <c>ApiExceptionFactory</c> fields
    /// also passes each field's title and type (<see cref="ApiExceptionFactoryRegistration.ProblemExample"/>), as legacy's
    /// <c>ApiExceptionFactoryResponseConvention</c> read the field's value.
    /// </summary>
    private static string RenderResponse(HttpResponseMetadataRegistration response)
    {
        var arguments = $"{response.StatusCode}, {(response.HasResponseBody ? "true" : "false")}, {RenderStringArray(response.ResultTypeNames)}, {RenderStringArray(response.BodyTypeNames)}";

        if (!response.ProblemExamples.IsDefaultOrEmpty)
        {
            arguments += $", global::System.Collections.Immutable.ImmutableArray.Create({string.Join(", ", response.ProblemExamples)})";
        }

        if (!response.ContentTypes.IsDefaultOrEmpty)
        {
            arguments += $", ContentTypes: {RenderStringArray(response.ContentTypes)}";
        }

        return $"new global::Blueprint.Model.OperationHttpResponseMetadata({arguments})";
    }

    private static string RenderStringArray(IEnumerable<string> values)
    {
        var renderedValues = values
            .Select(RenderStringLiteral)
            .ToArray();

        return renderedValues.Length == 0
            ? "global::System.Collections.Immutable.ImmutableArray<string>.Empty"
            : $"global::System.Collections.Immutable.ImmutableArray.Create<string>({string.Join(", ", renderedValues)})";
    }
}
