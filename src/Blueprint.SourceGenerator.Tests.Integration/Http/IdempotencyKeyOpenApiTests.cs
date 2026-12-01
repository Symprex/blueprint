using System.Text.Json;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using FluentAssertions;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves that the OpenAPI document describes an operation with an <c>[IdempotencyKey]</c> property as the pipeline
/// answers it (ADR 0002): the <c>Idempotency-Key</c> header is required and at most 255 characters, and the 400 the
/// pipeline answers a missing or invalid key with and the 422 it answers a key reused for a different request with are
/// both documented, under Legacy naming too, which leaves out the pipeline's other 400s.
/// </summary>
/// <remarks>
/// The fixture is <c>CreateIdempotentWidgetCommand</c> (<c>POST /idempotency/widgets</c>), which
/// <c>IdempotencyKeyIntegrationTests</c> drives. An operation without the attribute is unchanged: its header parameters
/// and responses are covered by the existing OpenAPI tests and the reference app's document snapshot.
/// </remarks>
public sealed class IdempotencyKeyOpenApiTests
{
    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void When_an_operation_has_an_idempotency_key_then_its_header_is_required(OpenApiSchemaNaming naming)
    {
        using var document = Render(naming);

        var header = Operation(document).GetProperty("parameters").EnumerateArray()
            .Single(static p => p.GetProperty("name").GetString() == "Idempotency-Key");

        header.GetProperty("in").GetString().Should().Be("header");
        header.GetProperty("required").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void When_an_operation_has_an_idempotency_key_then_its_header_is_a_non_empty_string_of_at_most_255_characters()
    {
        using var document = Render(OpenApiSchemaNaming.Default);

        var header = Operation(document).GetProperty("parameters").EnumerateArray()
            .Single(static p => p.GetProperty("name").GetString() == "Idempotency-Key");

        var schema = header.GetProperty("schema");
        schema.GetProperty("minLength").GetInt32().Should().Be(1);
        schema.GetProperty("maxLength").GetInt32().Should().Be(255);
        schema.TryGetProperty("nullable", out _).Should().BeFalse("a required key is never null");
    }

    [Fact]
    public void Under_legacy_naming_the_idempotency_400_and_422_are_documented_with_their_problems()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var responses = Operation(document).GetProperty("responses");

        ProblemTitles(responses.GetProperty("400")).Should().Equal("Invalid idempotency key");
        ProblemTitles(responses.GetProperty("422")).Should().Equal("Idempotency key reused for a different request");
    }

    [Fact]
    public void Under_default_naming_the_idempotency_400_and_422_are_problem_responses()
    {
        using var document = Render(OpenApiSchemaNaming.Default);

        var responses = Operation(document).GetProperty("responses");

        foreach (var status in new[] { "400", "422" })
        {
            responses.GetProperty(status).GetProperty("content").EnumerateObject()
                .Should().ContainSingle(static content => content.Name == "application/problem+json", $"the {status} is a problem document");
        }
    }

    private static JsonDocument Render(OpenApiSchemaNaming naming)
    {
        var (_, rendered) = OpenApiDocumentEndpoint.Create(
            new IntegrationTestBlueprintApp(),
            new OpenApiInfoOptions { SchemaNaming = naming });

        return JsonDocument.Parse(rendered.Json);
    }

    private static JsonElement Operation(JsonDocument document)
    {
        var path = document.RootElement.GetProperty("paths").EnumerateObject()
            .Single(static p => p.Name.EndsWith("/idempotency/widgets", StringComparison.Ordinal));

        return path.Value.GetProperty("post");
    }

    private static IEnumerable<string?> ProblemTitles(JsonElement response)
    {
        return response.GetProperty("content").EnumerateObject()
            .SelectMany(static content => content.Value.TryGetProperty("example", out var example)
                ? example.EnumerateObject().Select(static e => e.Value.GetProperty("value").GetProperty("title").GetString())
                : [])
            .Distinct();
    }
}
