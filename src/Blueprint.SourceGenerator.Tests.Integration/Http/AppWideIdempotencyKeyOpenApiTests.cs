using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Issue #242: the OpenAPI document describes a command an app's <c>UseIdempotencyKeys()</c> covers as the pipeline answers
/// it, though the command declares no key property (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide keys). Its <c>Idempotency-Key</c> header is optional
/// unless the app requires keys, a non-empty string of at most 255 characters, and the 400 and 422 the pipeline answers a bad
/// or reused key with are documented. A command the app does not cover, and every command of an app that does not opt in,
/// is described as before.
/// </summary>
public sealed class AppWideIdempotencyKeyOpenApiTests
{
    private const string CoveredPath = "/app-wide-idempotency/widgets";
    private const string UncoveredPath = "/app-wide-idempotency/unsaved-widgets";
    private const string HeaderBoundPath = "/app-wide-idempotency/header-bound-widgets";

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void A_covered_commands_idempotency_key_header_is_documented_and_optional(OpenApiSchemaNaming naming)
    {
        using var document = Render(naming, static builder => builder.UseIdempotencyKeys());

        var header = Header(document, CoveredPath);

        header.Should().NotBeNull("the app's key covers the command");
        header!.Value.GetProperty("in").GetString().Should().Be("header");
        header.Value.GetProperty("schema").GetProperty("type").GetString().Should().Be("string");
        (header.Value.TryGetProperty("required", out var required) && required.GetBoolean()).Should().BeFalse();
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void A_covered_commands_idempotency_key_header_is_a_non_empty_string_of_at_most_a_quoted_keys_512_characters(OpenApiSchemaNaming naming)
    {
        using var document = Render(naming, static builder => builder.UseIdempotencyKeys());

        var schema = Header(document, CoveredPath)!.Value.GetProperty("schema");

        schema.GetProperty("minLength").GetInt32().Should().Be(1);
        schema.GetProperty("maxLength").GetInt32().Should().Be(512);

        // The header is read through IdempotencyKey's check, which refuses a tab or a non-ASCII character; the document
        // used to leave that out, and under Legacy naming wrote no bounds at all, though a declared key's header had them.
        schema.GetProperty("pattern").GetString().Should().Be("^[ -~]*[!-~][ -~]*$");
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void A_covered_command_that_binds_the_header_itself_is_documented_with_the_keys_pattern(OpenApiSchemaNaming naming)
    {
        using var document = Render(naming, static builder => builder.UseIdempotencyKeys());

        var schema = Operation(document, HeaderBoundPath).GetProperty("parameters").EnumerateArray()
            .Single(static p => string.Equals(p.GetProperty("name").GetString(), "Idempotency-Key", StringComparison.OrdinalIgnoreCase))
            .GetProperty("schema");

        schema.GetProperty("pattern").GetString().Should().Be("^[ -~]*[!-~][ -~]*$");
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void When_the_app_also_requires_keys_a_covered_commands_header_is_required_and_never_null(OpenApiSchemaNaming naming)
    {
        using var document = Render(naming, static builder => builder.UseIdempotencyKeys().RequireIdempotencyKeys());

        var header = Header(document, CoveredPath)!.Value;

        header.GetProperty("required").GetBoolean().Should().BeTrue();
        header.GetProperty("schema").TryGetProperty("nullable", out _).Should().BeFalse();
    }

    [Fact]
    public void Under_legacy_naming_a_covered_commands_idempotency_400_and_422_are_documented()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy, static builder => builder.UseIdempotencyKeys());

        var responses = Operation(document, CoveredPath).GetProperty("responses");

        ProblemTitles(responses.GetProperty("400")).Should().Contain(PipelineHelpers.IdempotencyKeyInvalid.Title);
        ProblemTitles(responses.GetProperty("422")).Should().Contain(PipelineHelpers.IdempotencyKeyReused.Title);
    }

    [Fact]
    public void A_command_the_app_does_not_cover_has_no_idempotency_key_header_or_problems()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy, static builder => builder.UseIdempotencyKeys());

        Header(document, UncoveredPath).Should().BeNull("the command does not save, so is never rerun");
        IdempotencyProblemTitles(document, UncoveredPath).Should().BeEmpty();
    }

    [Fact]
    public void A_command_of_an_app_that_does_not_opt_in_has_no_idempotency_key_header_or_problems()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy, static _ => { });

        Header(document, CoveredPath).Should().BeNull();
        IdempotencyProblemTitles(document, CoveredPath).Should().BeEmpty();
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void A_covered_commands_responses_are_one_per_status(OpenApiSchemaNaming naming)
    {
        // The idempotency 400 and 422 used to be appended beside the 400 and 422 the command already had, so the document had
        // two properties for each status, and a reader keeping the last lost the validation schema.
        using var document = Render(naming, static builder => builder.UseIdempotencyKeys());

        var statuses = Operation(document, CoveredPath).GetProperty("responses").EnumerateObject().Select(static r => r.Name).ToList();

        statuses.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void A_covered_command_that_binds_the_header_itself_documents_it_once(OpenApiSchemaNaming naming)
    {
        // The command binds Idempotency-Key to a property of its own, without [IdempotencyKey], so is still covered.
        using var document = Render(naming, static builder => builder.UseIdempotencyKeys());

        var headers = Operation(document, HeaderBoundPath).GetProperty("parameters").EnumerateArray()
            .Where(static p => string.Equals(p.GetProperty("name").GetString(), "Idempotency-Key", StringComparison.OrdinalIgnoreCase))
            .ToList();

        headers.Should().ContainSingle();
    }

    private static JsonDocument Render(OpenApiSchemaNaming naming, Action<BlueprintServiceBuilder> configure)
    {
        using var services = new ServiceCollection().AddLogging().AddIntegrationTestBlueprintApi(configure).BuildServiceProvider();

        var (_, rendered) = OpenApiDocumentEndpoint.Create(
            services.GetRequiredService<IntegrationTestBlueprintApp>(),
            new OpenApiInfoOptions { SchemaNaming = naming });

        return JsonDocument.Parse(rendered.Json);
    }

    private static JsonElement? Header(JsonDocument document, string path)
    {
        return Operation(document, path).TryGetProperty("parameters", out var parameters)
            ? parameters.EnumerateArray().Cast<JsonElement?>().SingleOrDefault(static p => p!.Value.GetProperty("name").GetString() == "Idempotency-Key")
            : null;
    }

    private static JsonElement Operation(JsonDocument document, string path)
    {
        var match = document.RootElement.GetProperty("paths").EnumerateObject()
            .Single(p => p.Name.EndsWith(path, StringComparison.Ordinal));

        return match.Value.GetProperty("post");
    }

    private static IEnumerable<string?> IdempotencyProblemTitles(JsonDocument document, string path)
    {
        return Operation(document, path).GetProperty("responses").EnumerateObject()
            .SelectMany(static response => ProblemTitles(response.Value))
            .Where(static title => title == PipelineHelpers.IdempotencyKeyInvalid.Title || title == PipelineHelpers.IdempotencyKeyReused.Title);
    }

    private static IEnumerable<string?> ProblemTitles(JsonElement response)
    {
        return response.TryGetProperty("content", out var content)
            ? content.EnumerateObject()
                .SelectMany(static c => c.Value.TryGetProperty("example", out var example) && example.ValueKind == JsonValueKind.Object
                    ? example.EnumerateObject().Where(static e => e.Value.ValueKind == JsonValueKind.Object && e.Value.TryGetProperty("value", out _))
                        .Select(static e => e.Value.GetProperty("value").TryGetProperty("title", out var t) ? t.GetString() : null)
                    : [])
                .Distinct()
            : [];
    }
}
