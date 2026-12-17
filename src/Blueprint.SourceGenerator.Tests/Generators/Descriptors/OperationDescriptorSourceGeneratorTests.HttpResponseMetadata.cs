using AwesomeAssertions;

namespace Blueprint.SourceGenerator.Tests.Generators.OperationDescriptor;

public class OperationDescriptorSourceGeneratorTestsHttpResponseMetadata
{
    [Fact]
    public void When_http_operation_declares_success_contract_and_default_failure_outcomes_then_generated_descriptor_sets_http_response_metadata_feature_data()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;

            [Blueprint.Model.Attributes.RootLink("/openapi/http-response-metadata")]
            public partial class HttpResponseMetadataOperation : IQuery<OkResult<string>> {}
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("HttpResponseMetadataOperationDescriptor"));

        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("new global::Blueprint.Model.OperationHttpResponseMetadataFeatureData(");
        descriptorSource.Should().Contain("new global::Blueprint.Model.OperationHttpResponseMetadata(200");

        // HTTP operations default to authenticated, so failure responses include 401
        descriptorSource.Should().Contain(".AddRange(global::Blueprint.Model.WellKnownFeatureData.AuthenticatedFailureResponses)",
            "HTTP operations default to authenticated and their failure responses should include 401");
        descriptorSource.Should().Contain("\"Blueprint.Runtime.Exec.OkResult<string>\"");
    }

    [Fact]
    public void When_http_operation_has_must_be_authenticated_then_generated_descriptor_includes_401_response()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;

            [Blueprint.Model.Attributes.RootLink("/auth-op")]
            [Blueprint.Model.Attributes.MustBeAuthenticated]
            public partial class AuthenticatedGetOperation : IQuery<OkResult<string>> {}
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("AuthenticatedGetOperationDescriptor"));

        // Success + [401, 422, 500] tail → AddRange(AuthenticatedFailureResponses)
        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("AuthenticatedFailureResponses");
    }

    [Fact]
    public void When_http_command_has_body_binding_then_generated_descriptor_includes_400_401_and_415_responses()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;

            [Blueprint.Model.Attributes.RootLink("/body-op")]
            public partial class BodyBoundCommand : ICommand
            {
                public string Name { get; set; } = string.Empty;
            }
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("BodyBoundCommandDescriptor"));

        // HTTP operations default to authenticated, so body-bound ops include 401
        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("AuthenticatedBodyBindingFailureResponsesFeatureData");
    }

    [Fact]
    public void When_http_command_has_body_binding_and_must_be_authenticated_then_generated_descriptor_includes_400_401_and_415_responses()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;

            [Blueprint.Model.Attributes.RootLink("/auth-body-op")]
            [Blueprint.Model.Attributes.MustBeAuthenticated]
            public partial class AuthenticatedBodyBoundCommand : ICommand
            {
                public string Name { get; set; } = string.Empty;
            }
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("AuthenticatedBodyBoundCommandDescriptor"));

        // Failures-only [400, 401, 415, 422, 500] → AuthenticatedBodyBindingFailureResponsesFeatureData constant
        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("AuthenticatedBodyBindingFailureResponsesFeatureData");
    }

    [Fact]
    public void When_http_operation_declares_success_contract_and_default_failure_outcomes_then_generated_descriptor_sets_http_response_body_type_metadata()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;

            [Blueprint.Model.Attributes.RootLink("/openapi/http-response-metadata")]
            public partial class HttpResponseBodyTypeOperation : IQuery<OkResult<string>> {}
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("HttpResponseBodyTypeOperationDescriptor"));

        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("\"string\"");
        descriptorSource.Should().Contain("\"Microsoft.AspNetCore.Mvc.ValidationProblemDetails\"");
        descriptorSource.Should().Contain("\"Microsoft.AspNetCore.Mvc.ProblemDetails\"");
    }

    [Theory]
    [InlineData("System.Collections.Generic.List<string>", "string[]")]
    [InlineData("System.Collections.Generic.IList<string>", "string[]")]
    [InlineData("System.Collections.Generic.IReadOnlyList<string>", "string[]")]
    [InlineData("System.Collections.Generic.ICollection<string>", "string[]")]
    [InlineData("System.Collections.Generic.IReadOnlyCollection<string>", "string[]")]
    [InlineData("System.Collections.Generic.IEnumerable<string>", "string[]")]
    public void When_plain_clr_collection_return_type_then_body_type_name_uses_array_notation(string collectionType, string expectedBodyTypeName)
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile($$"""
            using Blueprint.Runtime.Exec;
            using System.Collections.Generic;

            [Blueprint.Model.Attributes.RootLink("/openapi/collection-return")]
            public partial class CollectionReturnOperation : IQuery<{{collectionType}}> {}
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("CollectionReturnOperationDescriptor"));

        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain($"\"{expectedBodyTypeName}\"",
            $"Collection return type {collectionType} should normalize to array notation {expectedBodyTypeName}");
    }

    [Fact]
    public void When_array_return_type_then_body_type_name_uses_array_notation()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;

            [Blueprint.Model.Attributes.RootLink("/openapi/array-return")]
            public partial class ArrayReturnOperation : IQuery<string[]> {}
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("ArrayReturnOperationDescriptor"));

        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("\"string[]\"",
            "Array return type should produce array notation body type name");
    }

    [Fact]
    public void When_ok_result_wraps_collection_then_body_type_name_uses_array_notation()
    {
        var result = OperationDescriptorSourceGeneratorTests.Compile("""
            using Blueprint.Runtime.Exec;
            using System.Collections.Generic;

            public class TemplateResource { public string Name { get; set; } = ""; }

            [Blueprint.Model.Attributes.RootLink("/openapi/ok-collection")]
            public partial class OkCollectionReturnOperation : IQuery<OkResult<List<TemplateResource>>> {}
            """);

        result.Diagnostics.Should().BeEmpty();

        var descriptorSource = result.Output
            .Select(static tree => tree.ToString())
            .FirstOrDefault(static source => source.Contains("OkCollectionReturnOperationDescriptor"));

        descriptorSource.Should().NotBeNull();
        descriptorSource!.Should().Contain("\"TestNamespace.TemplateResource[]\"",
            "OkResult<List<T>> should normalize the inner collection to array notation");
    }
}
