using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Blueprint.Model;
using Blueprint.Runtime.Http;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.BlueprintAppModel;

public class AppModelOpenApiSchemaProjectionContextPropertyMetadataTests
{
    [Fact]
    public void When_serializer_metadata_exposes_object_properties_then_schema_projection_context_projects_property_types_and_constraints()
    {
        var app = new PropertyMetadataBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var schema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == nameof(SchemaPropertyMetadataResponse));

        schema.Kind.Should().Be(OpenApiSchemaKind.Object);
        schema.PropertyNames.Should().Equal("Child", "Count", "Enabled", "Extensions", "Id", "Metadata", "Tags");
        schema.Properties.Select(static property => property.Name).Should().Equal("Child", "Count", "Enabled", "Extensions", "Id", "Metadata", "Tags");

        var childProperty = schema.Properties.Single(static property => property.Name == "Child");
        childProperty.Kind.Should().Be(OpenApiSchemaKind.Object);
        childProperty.IsRequired.Should().BeFalse();
        childProperty.IsExtensionData.Should().BeFalse();

        var countProperty = schema.Properties.Single(static property => property.Name == "Count");
        countProperty.Kind.Should().Be(OpenApiSchemaKind.Integer);
        countProperty.IsRequired.Should().BeFalse();
        countProperty.IsExtensionData.Should().BeFalse();

        var enabledProperty = schema.Properties.Single(static property => property.Name == "Enabled");
        enabledProperty.Kind.Should().Be(OpenApiSchemaKind.Boolean);
        enabledProperty.IsRequired.Should().BeFalse();
        enabledProperty.IsExtensionData.Should().BeFalse();

        // The [JsonExtensionData] bucket is documented as a property of its own, as legacy documented it, and the schema
        // records that it is open to further members.
        var extensionsProperty = schema.Properties.Single(static property => property.Name == "Extensions");
        extensionsProperty.Kind.Should().Be(OpenApiSchemaKind.Object);
        extensionsProperty.IsRequired.Should().BeFalse();
        extensionsProperty.IsExtensionData.Should().BeFalse();
        schema.HasExtensionData.Should().BeTrue();

        var idProperty = schema.Properties.Single(static property => property.Name == "Id");
        idProperty.Kind.Should().Be(OpenApiSchemaKind.String);
        idProperty.IsRequired.Should().BeTrue();
        idProperty.IsExtensionData.Should().BeFalse();

        var metadataProperty = schema.Properties.Single(static property => property.Name == "Metadata");
        metadataProperty.Kind.Should().Be(OpenApiSchemaKind.Object);
        metadataProperty.IsRequired.Should().BeFalse();
        metadataProperty.IsExtensionData.Should().BeFalse();

        var tagsProperty = schema.Properties.Single(static property => property.Name == "Tags");
        tagsProperty.Kind.Should().Be(OpenApiSchemaKind.Array);
        tagsProperty.IsRequired.Should().BeFalse();
        tagsProperty.IsExtensionData.Should().BeFalse();
    }

    [Fact]
    public void When_serializer_metadata_and_validation_attributes_expose_constraints_then_schema_projection_context_projects_supported_constraint_metadata()
    {
        var app = new ValidationConstraintBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var schema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == nameof(SchemaValidationConstraintsResponse));

        var codeProperty = schema.Properties.Single(static property => property.Name == "Code");
        codeProperty.MinLength.Should().Be(4);
        codeProperty.MaxLength.Should().Be(12);
        codeProperty.Pattern.Should().Be("^[A-Z0-9]+$");

        var positiveCountProperty = schema.Properties.Single(static property => property.Name == "PositiveCount");
        positiveCountProperty.Minimum.Should().Be(0m);
        positiveCountProperty.IsMinimumExclusive.Should().BeTrue();
        positiveCountProperty.Maximum.Should().BeNull();

        var quantityProperty = schema.Properties.Single(static property => property.Name == "Quantity");
        quantityProperty.Minimum.Should().Be(1m);
        quantityProperty.Maximum.Should().Be(10m);
        quantityProperty.IsMinimumExclusive.Should().BeFalse();
        quantityProperty.IsMaximumExclusive.Should().BeFalse();
    }

    private sealed class PropertyMetadataBlueprintApp : BlueprintApp
    {
        public PropertyMetadataBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(PropertyMetadataOperationShell), "SchemaPropertyMetadata", "test-fixture");
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([typeof(SchemaPropertyMetadataResponse).FullName!]));

            this.AppOwnedSerializerContext = new SchemaPropertyMetadataJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(SchemaPropertyMetadataJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [typeof(SchemaPropertyMetadataResponse)];
            this.AppOwnedSerializerContextBodyTypeNames = [typeof(SchemaPropertyMetadataResponse).FullName!];

            this.Register(descriptor);
        }
    }

    private sealed class PropertyMetadataOperationShell;

    [Fact]
    public void When_property_has_no_setter_then_schema_projection_context_projects_IsReadOnly_true()
    {
        var app = new ReadOnlyMetadataBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var schema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == nameof(ReadOnlyPropertyResponse));

        var readOnlyProperty = schema.Properties.Single(static property => property.Name == "ComputedValue");
        readOnlyProperty.IsReadOnly.Should().BeTrue("getter-only properties should be marked read-only");

        var writableProperty = schema.Properties.Single(static property => property.Name == "Name");
        writableProperty.IsReadOnly.Should().BeFalse("properties with a setter should not be marked read-only");
    }

    [Fact]
    public void When_property_has_ReadOnly_attribute_then_schema_projection_context_projects_IsReadOnly_true()
    {
        var app = new ReadOnlyMetadataBlueprintApp();
        var documentContext = OpenApiDocumentBuilderContext.Create(app);

        var schemaContext = OpenApiSchemaProjectionContext.Create(documentContext);
        var schema = schemaContext.Schemas.Single(static schema => schema.BodyTypeName == nameof(ReadOnlyPropertyResponse));

        var attributeReadOnly = schema.Properties.Single(static property => property.Name == "Slug");
        attributeReadOnly.IsReadOnly.Should().BeTrue("[ReadOnly(true)] properties should be marked read-only");
    }

    [Fact]
    public void When_the_serializer_metadata_names_no_member_then_a_resources_links_are_still_projected_read_only()
    {
        // Metadata may leave a property's member out, and "$links" names none to look it up by.
        var app = new MemberlessMetadataBlueprintApp();

        var schemaContext = OpenApiSchemaProjectionContext.Create(OpenApiDocumentBuilderContext.Create(app));

        schemaContext.Schemas.Single(static schema => schema.BodyTypeName == nameof(MemberlessLinksApiResource))
            .Properties.Single(static property => property.Name == "$links")
            .IsReadOnly.Should().BeTrue();
    }

    private sealed class MemberlessMetadataBlueprintApp : BlueprintApp
    {
        public MemberlessMetadataBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(ReadOnlyOperationShell), "MemberlessPropertyMetadata", "test-fixture");
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([typeof(MemberlessLinksApiResource).FullName!]));

            this.AppOwnedSerializerContext = new MemberlessContext();
            this.AppOwnedSerializerContextType = typeof(MemberlessContext);
            this.AppOwnedSerializerContextBodyTypes = [typeof(MemberlessLinksApiResource)];
            this.AppOwnedSerializerContextBodyTypeNames = [typeof(MemberlessLinksApiResource).FullName!];

            this.Register(descriptor);
        }
    }

    /// <summary>The generated metadata, with no property saying which member it is.</summary>
    private sealed class MemberlessContext() : JsonSerializerContext(null)
    {
        private readonly JsonSerializerOptions _options = new() { TypeInfoResolver = MemberlessLinksJsonContext.Default };

        protected override JsonSerializerOptions? GeneratedSerializerOptions => null;

        public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type)
        {
            var typeInfo = ((System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver)MemberlessLinksJsonContext.Default).GetTypeInfo(type, this._options);

            foreach (var property in typeInfo?.Properties ?? [])
            {
                property.AttributeProvider = null;
            }

            return typeInfo;
        }
    }

    private sealed class ReadOnlyMetadataBlueprintApp : BlueprintApp
    {
        public ReadOnlyMetadataBlueprintApp()
        {
            var descriptor = new ApiOperationDescriptor(typeof(ReadOnlyOperationShell), "ReadOnlyPropertyMetadata", "test-fixture");
            descriptor.SetFeatureData(new OperationHostExposureFeatureData(["http"]));
            descriptor.SetFeatureData(new OperationSerializerContextCoverageFeatureData([typeof(ReadOnlyPropertyResponse).FullName!]));

            this.AppOwnedSerializerContext = new ReadOnlyPropertyJsonContext(new JsonSerializerOptions());
            this.AppOwnedSerializerContextType = typeof(ReadOnlyPropertyJsonContext);
            this.AppOwnedSerializerContextBodyTypes = [typeof(ReadOnlyPropertyResponse)];
            this.AppOwnedSerializerContextBodyTypeNames = [typeof(ReadOnlyPropertyResponse).FullName!];

            this.Register(descriptor);
        }
    }

    private sealed class ReadOnlyOperationShell;
}

public sealed class SchemaPropertyMetadataResponse
{
    public SchemaPropertyMetadataChild? Child { get; init; }

    public int Count { get; init; }

    public bool Enabled { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; set; }

    public required string Id { get; init; }

    public Dictionary<string, string> Metadata { get; init; } = new(StringComparer.Ordinal);

    public List<string> Tags { get; init; } = [];
}

public sealed class SchemaPropertyMetadataChild
{
    public bool Enabled { get; init; }
}

[JsonSerializable(typeof(SchemaPropertyMetadataResponse))]
public partial class SchemaPropertyMetadataJsonContext : JsonSerializerContext;

public sealed class ReadOnlyPropertyResponse
{
    public string Name { get; set; } = string.Empty;

    public string ComputedValue { get; } = string.Empty;

    [System.ComponentModel.ReadOnly(true)]
    public string Slug { get; set; } = string.Empty;
}

[JsonSerializable(typeof(ReadOnlyPropertyResponse))]
public partial class ReadOnlyPropertyJsonContext : JsonSerializerContext;

public sealed partial class MemberlessLinksApiResource : Blueprint.Model.ApiResource;

[JsonSerializable(typeof(MemberlessLinksApiResource))]
public partial class MemberlessLinksJsonContext : JsonSerializerContext;
