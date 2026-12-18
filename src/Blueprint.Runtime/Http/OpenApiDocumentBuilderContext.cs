using System.Collections.Frozen;
using System.Collections.Immutable;
using Blueprint.Model;

namespace Blueprint.Runtime.Http;

/// <summary>
/// Captures the app-owned serializer declaration plus the HTTP-exposed operation metadata that a later OpenAPI document
/// builder will consume, so schema/document work can stay on stable runtime contracts instead of rediscovering
/// descriptor or serializer facts ad hoc.
/// </summary>
/// <param name="App">The constructed Blueprint app that owns the serializer declaration and registered operations.</param>
/// <param name="DeclaredSerializerContextType">The app-owned serializer context type when the app declares one.</param>
/// <param name="DeclaredSerializerContextBodyTypeNames">The distinct body payload CLR type names declared by the app-owned serializer context.</param>
/// <param name="Operations">
/// The HTTP-exposed operations prepared for OpenAPI document building: those on the HTTP host whose
/// <see cref="ApiOperationDescriptor.IsExposed"/> is <see langword="true"/>.
/// </param>
public sealed record OpenApiDocumentBuilderContext(
    BlueprintApp App,
    Type? DeclaredSerializerContextType,
    ImmutableArray<string> DeclaredSerializerContextBodyTypeNames,
    ImmutableArray<OpenApiDocumentOperationContext> Operations)
{
    private const string HttpHostName = "http";

    /// <summary>
    /// Creates a deterministic OpenAPI document-builder snapshot from the app-owned serializer declaration and the
    /// descriptor metadata already published for HTTP-exposed operations.
    /// </summary>
    /// <param name="app">The constructed Blueprint app to inspect.</param>
    /// <returns>The document-builder context for the app.</returns>
    public static OpenApiDocumentBuilderContext Create(BlueprintApp app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var declaredBodyTypeNames = app.AppOwnedSerializerContextBodyTypeNames;
        var declaredBodyTypeNameSet = declaredBodyTypeNames.ToFrozenSet(StringComparer.Ordinal);

        // An operation that is not exposed — [UnexposedOperation], or a Rebus message handled through the pipeline — is
        // still routed, but is not part of the published API, so it is left out of the document as legacy Blueprint left
        // it out.
        var operations = app.GetOperationsForHost(HttpHostName)
            .Where(static operation => operation.IsExposed)
            .OrderBy(static operation => operation.Name, StringComparer.Ordinal)
            .Select(operation => CreateOperationContext(operation, declaredBodyTypeNameSet))
            .ToImmutableArray();

        return new OpenApiDocumentBuilderContext(
            app,
            app.AppOwnedSerializerContextType,
            declaredBodyTypeNames,
            operations);
    }

    private static OpenApiDocumentOperationContext CreateOperationContext(
        ApiOperationDescriptor operation,
        FrozenSet<string> declaredBodyTypeNameSet)
    {
        var responses = operation.TryGetFeatureData<OperationHttpResponseMetadataFeatureData>(out var responseMetadata)
            ? responseMetadata.Responses
            : ImmutableArray<OperationHttpResponseMetadata>.Empty;

        // App-wide keys (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, #242): the command declares no key, so its generated metadata has no idempotency 400 or
        // 422; the app's UseIdempotencyKeys() covers it at run time, and the pipeline then answers a bad key and a key reused
        // for a different request with these, as it does a declared key.
        if (operation.AppWideIdempotencyKey)
        {
            responses = AddIdempotencyProblem(responses, 400, Runtime.Exec.PipelineHelpers.IdempotencyKeyInvalid);
            responses = AddIdempotencyProblem(responses, 422, Runtime.Exec.PipelineHelpers.IdempotencyKeyReused);
        }

        var requiredBodyTypeNames = operation.TryGetFeatureData<OperationSerializerContextCoverageFeatureData>(out var serializerCoverage)
            ? serializerCoverage.BodyTypeNames
            : ImmutableArray<string>.Empty;
        var missingBodyTypeNames = requiredBodyTypeNames
            .Where(requiredBodyTypeName => !declaredBodyTypeNameSet.Contains(requiredBodyTypeName))
            .ToImmutableArray();

        return new OpenApiDocumentOperationContext(
            operation,
            responses,
            requiredBodyTypeNames,
            missingBodyTypeNames,
            missingBodyTypeNames.IsEmpty);
    }

    // The generated metadata has one response per status, with the results, bodies and problems of everything answering at
    // that status merged into it. An idempotency problem is merged into the response it shares a status with in the same
    // way, so the document never lists a status twice.
    private static ImmutableArray<OperationHttpResponseMetadata> AddIdempotencyProblem(
        ImmutableArray<OperationHttpResponseMetadata> responses,
        int statusCode,
        ApiExceptionFactory factory)
    {
        const string resultTypeName = "Blueprint.ApiException";
        const string bodyTypeName = "Microsoft.AspNetCore.Mvc.ProblemDetails";
        var example = new OperationProblemExample(factory.Title, factory.Type);

        for (var i = 0; i < responses.Length; i++)
        {
            var existing = responses[i];

            if (existing.StatusCode == statusCode)
            {
                return responses.SetItem(i, existing with
                {
                    HasResponseBody = true,
                    ResultTypeNames = [.. existing.ResultTypeNames.Append(resultTypeName).Distinct(StringComparer.Ordinal)],
                    BodyTypeNames = [.. existing.BodyTypeNames.Append(bodyTypeName).Distinct(StringComparer.Ordinal)],
                    ProblemExamples = [.. (existing.ProblemExamples.IsDefault ? [] : existing.ProblemExamples).Append(example).Distinct()],
                });
            }
        }

        return [.. responses.Append(new OperationHttpResponseMetadata(statusCode, true, [resultTypeName], [bodyTypeName], [example])).OrderBy(static r => r.StatusCode)];
    }
}

/// <summary>
/// Captures the per-operation metadata that a later OpenAPI document builder needs to decide whether the app-owned
/// serializer declaration covers the descriptor-published HTTP response contract.
/// </summary>
/// <param name="Operation">The HTTP-exposed operation descriptor.</param>
/// <param name="Responses">The HTTP response metadata already published for the operation.</param>
/// <param name="RequiredSerializerContextBodyTypeNames">The distinct serializer-context body payload CLR type names the operation requires.</param>
/// <param name="MissingSerializerContextBodyTypeNames">The required body payload CLR type names not covered by the app-owned serializer declaration.</param>
/// <param name="IsSerializerContextCoverageSatisfied">Whether the app-owned serializer declaration covers all required body payload CLR type names for the operation.</param>
public sealed record OpenApiDocumentOperationContext(
    ApiOperationDescriptor Operation,
    ImmutableArray<OperationHttpResponseMetadata> Responses,
    ImmutableArray<string> RequiredSerializerContextBodyTypeNames,
    ImmutableArray<string> MissingSerializerContextBodyTypeNames,
    bool IsSerializerContextCoverageSatisfied);
