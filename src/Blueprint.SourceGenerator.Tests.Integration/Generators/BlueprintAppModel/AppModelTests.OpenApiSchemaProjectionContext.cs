using AwesomeAssertions;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.BlueprintAppModel;

public class AppModelOpenApiSchemaProjectionContextTests
{
    [Fact]
    public void When_http_operation_serializer_requirements_are_covered_then_schema_projection_context_projects_schema_entries_for_the_covered_body_types()
    {
        var app = new IntegrationTestBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var stringSchema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == "string");
        var validationProblemDetailsSchema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == "ValidationProblemDetails");
        var problemDetailsSchema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == "ProblemDetails");

        schemaContext.Schemas.Select(static schema => schema.BodyTypeName).Should().Equal(
            "AlwaysExpandTestEmployee",
            "ArrayEnumParameterAuditApiResource",
            "ArrayEnumParameterInvoiceApiResource",
            "BodyFormatResult",
            "CatchAllFolderApiResource",
            "CollisionHolderApiResource",
            "CollisionItem",
            "CollisionItem2",
            "CollisionItemApiResource",
            "CollisionKindApiResource",
            "CollisionMatch",
            "CollisionMatchApiResource",
            "CollisionPreviewApiResource",
            "CollisionTrailApiResource",
            "ComparisonBoundApiResource",
            "ConvertedCollectionApiResource",
            "ConvertedCollectionItem",
            "ConvertedCollectionItemPhoto",
            "DeclaredCollectionBodyItem",
            "DepartmentResource",
            "DictionaryShapeApiResource",
            "DictionaryShapeChild",
            "E2EConflictDetail",
            "E2EJobAcceptedPayload",
            "E2EWidgetResponse",
            "EnumItemsResource",
            "EnvelopeMatch",
            "EnvelopeMatch2",
            "EnvelopeMatch3",
            "ExpandableOfDepartment",
            "ExpandableOfLocation",
            "ExpandableOfOwner",
            "ExpandableTestEmployee",
            "ExportJobApiResource",
            "ExtensionBucketJsonElement",
            "ExtensionBucketNonNullDictionary",
            "ExtensionBucketNonNullValues",
            "ExtensionBucketNullableValues",
            "ExtensionShapeApiResource",
            "GrantFolderApiResource",
            "Guid",
            "HrefUnlinkedApiResource",
            "HrefWidgetApiResource",
            "HrefWidgetSecretPartialApiResource",
            "IdempotentGatedApiResource",
            "IdempotentWidgetApiResource",
            "LegacyEventWidgetApiResource",
            "LegacyShapeAddress",
            "LegacyShapeBillingAccount",
            "LegacyShapeClosedInfo",
            "LegacyShapeContact",
            "LegacyShapeCoordinate",
            "LegacyShapeCountryApiResource",
            "LegacyShapeListApiResourceOfLegacyShapeCountry",
            "LegacyShapeRun",
            "LegacyShapeTenantApiResource",
            "LinkAuthCodeRef",
            "LinkAuthTenantApiResource",
            "LinkAuthTenantRef",
            "LinkAuthUserApiResource",
            "LinkTestApiResource",
            "LinkWireOrderApiResource",
            "LinkWireOrderLineApiResource",
            "LinkWireWidgetApiResource",
            "ListApiResourceOfGrantFolder",
            "ListApiResourceOfLinkAuthTenant",
            "ListApiResourceOfLinkWireWidget",
            "LocationResource",
            "MappedLinkApiResource",
            "MinLengthShapeApiResource",
            "MinLengthShapeToken",
            "MultiExpandableTestEmployee",
            "NestedLinkChildApiResource",
            "NestedLinkHolderApiResource",
            "NestedLinkInnerApiResource",
            "NestedLinkListedItemApiResource",
            "NestedValidationAddress",
            "NestedValidationItem",
            "NodaTimeEchoResponse",
            "OperationIdMixedLinkApiResource",
            "OperationInputSchemaAddress",
            "OperationInputSchemaOwnerApiResource",
            "OwnerApiResource",
            "PagedApiResourceOfLegacyShapeTenant",
            "ParameterTitlesApiResource",
            "ProblemDetails",
            "RefWrapperApiResource",
            "RelLessLinkWireWidgetApiResource",
            "RequiredShapeApiResource",
            "RequiredShapeChild",
            "SampleWidgetApiResource",
            "SystemTypeApiResource",
            "TemplateApiResource",
            "TypedIdWidgetApiResource",
            "UnexposedFixtureApiResource",
            "UpstreamNoteApiResource",
            "ValidationProblemDetails",
            "XmlDocChild",
            "XmlDocDerived",
            "XmlDocDescribedType",
            "XmlDocGenericOfXmlDocChild",
            "XmlDocShape",
            "string");

        stringSchema.Kind.Should().Be(OpenApiSchemaKind.String);
        stringSchema.IsCoveredBySerializerContext.Should().BeTrue();
        stringSchema.PropertyNames.Should().BeEmpty();

        validationProblemDetailsSchema.Kind.Should().Be(OpenApiSchemaKind.Object);
        validationProblemDetailsSchema.IsCoveredBySerializerContext.Should().BeTrue();
        validationProblemDetailsSchema.PropertyNames.Should().Contain("errors");

        problemDetailsSchema.Kind.Should().Be(OpenApiSchemaKind.Object);
        problemDetailsSchema.IsCoveredBySerializerContext.Should().BeTrue();
        problemDetailsSchema.PropertyNames.Should().Contain(["detail", "status", "title"]);
    }

    [Fact]
    public void When_http_operation_serializer_requirements_are_not_covered_then_schema_projection_context_excludes_missing_body_types()
    {
        var app = new NoSerializerContextBlueprintApp();
        app.Register(HttpResponseMetadataQueryOp.Configure());
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);

        schemaContext.Schemas.Should().BeEmpty();
    }

    [Fact]
    public void When_body_type_has_description_attribute_then_schema_description_is_projected()
    {
        var app = new IntegrationTestBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var linkTestSchema = schemaContext.Schemas.Single(
            static schema => schema.BodyTypeName == "LinkTestApiResource");

        linkTestSchema.Description.Should().Be("A test resource used for link population integration tests.");
    }

    [Fact]
    public void When_body_type_has_no_description_attribute_then_schema_description_is_null()
    {
        var app = new IntegrationTestBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var guidSchema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == "Guid");

        guidSchema.Description.Should().BeNull();
    }

    private sealed class NoSerializerContextBlueprintApp : Blueprint.Model.BlueprintApp;
}
