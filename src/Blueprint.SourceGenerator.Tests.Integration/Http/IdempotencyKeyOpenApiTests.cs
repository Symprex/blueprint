using System.Text.Json;
using Blueprint.HttpClient;
using Blueprint.Idempotency;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves that the OpenAPI document describes an operation with an <c>[IdempotencyKey]</c> property as the pipeline
/// answers it (ADR 0003): the <c>Idempotency-Key</c> header is required and at most 255 characters, and the 400 the
/// pipeline answers a missing or invalid key with and the 422 it answers a key reused for a different request with are
/// both documented, under Legacy naming too, which leaves out the pipeline's other 400s.
/// </summary>
/// <remarks>
/// <para>
/// Three operations are described so: <c>CreateIdempotentWidgetCommand</c> (<c>POST /idempotency/widgets</c>), which holds
/// the store and which <c>IdempotencyKeyIntegrationTests</c> drives; an <c>[Expose]</c> gateway over an opted-in operation,
/// which passes the inner 400 and 422 back; and a hand-written forward whose key is <c>Forwarded</c>. The last two are the
/// front door a client is generated from (Signature365 #8054), and store nothing.
/// </para>
/// <para>
/// An operation without the attribute is unchanged: its header parameters and responses are covered by the existing
/// OpenAPI tests and the reference app's document snapshot.
/// </para>
/// </remarks>
public sealed class IdempotencyKeyOpenApiTests
{
    private const string StoredPath = "/idempotency/widgets";
    private const string GatewayPath = "/idempotency/gateway/template-export-jobs";
    private const string ForwardedPath = "/idempotency/forwarded-widgets";
    private const string RequiredPath = "/idempotency/required-widgets";
    private const string NonNullablePath = "/idempotency/non-nullable-key-widgets";

    public static TheoryData<string, OpenApiSchemaNaming> PathsAndNamings => new()
    {
        { StoredPath, OpenApiSchemaNaming.Default },
        { StoredPath, OpenApiSchemaNaming.Legacy },
        { GatewayPath, OpenApiSchemaNaming.Default },
        { GatewayPath, OpenApiSchemaNaming.Legacy },
        { ForwardedPath, OpenApiSchemaNaming.Default },
        { ForwardedPath, OpenApiSchemaNaming.Legacy },
    };

    public static TheoryData<string> Paths => new() { StoredPath, GatewayPath, ForwardedPath, RequiredPath };

    [Theory]
    [MemberData(nameof(PathsAndNamings))]
    public void By_default_an_operations_idempotency_key_header_is_optional(string path, OpenApiSchemaNaming naming)
    {
        // An older client that sends no key keeps working, so a client generated from the document need not send one (#213).
        using var document = Render(naming);

        var header = Header(document, path);

        header.GetProperty("in").GetString().Should().Be("header");
        (header.TryGetProperty("required", out var required) && required.GetBoolean()).Should().BeFalse();
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void Under_the_non_nullable_required_rule_a_key_that_is_not_forced_is_optional_though_its_property_is_not_nullable(OpenApiSchemaNaming naming)
    {
        // The rule marks a non-nullable property required, as legacy did. A key declared as a non-nullable string used to be
        // required by it, so a generated client had to send a key the pipeline lets it leave out.
        using var document = Render(naming, requiredProperties: OpenApiRequiredProperties.NonNullable);

        var header = Header(document, NonNullablePath);

        (header.TryGetProperty("required", out var required) && required.GetBoolean()).Should().BeFalse();
        Header(document, RequiredPath).GetProperty("required").GetBoolean().Should().BeTrue("a forced key is still required");
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void The_idempotency_key_header_of_an_operation_that_requires_its_key_is_required_and_never_null(OpenApiSchemaNaming naming)
    {
        using var document = Render(naming);

        var header = Header(document, RequiredPath);

        header.GetProperty("required").GetBoolean().Should().BeTrue();
        header.GetProperty("schema").TryGetProperty("nullable", out _).Should().BeFalse("a required key is never null");
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void The_idempotency_key_header_of_every_operation_of_an_app_that_requires_keys_is_required(OpenApiSchemaNaming naming)
    {
        // As AdminPortal makes the choice for its whole app, the gateway's and the forward's keys included.
        using var services = new ServiceCollection().AddLogging()
            .AddIntegrationTestBlueprintApi(static builder => builder.RequireIdempotencyKeys())
            .BuildServiceProvider();

        using var document = Render(naming, services.GetRequiredService<IntegrationTestBlueprintApp>());

        foreach (var path in new[] { StoredPath, GatewayPath, ForwardedPath })
        {
            Header(document, path).GetProperty("required").GetBoolean().Should().BeTrue(path);
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void When_an_operation_has_an_idempotency_key_then_its_header_is_a_non_empty_string_of_at_most_255_characters(string path)
    {
        using var document = Render(OpenApiSchemaNaming.Default);

        var schema = Header(document, path).GetProperty("schema");

        schema.GetProperty("minLength").GetInt32().Should().Be(1);
        schema.GetProperty("maxLength").GetInt32().Should().Be(255);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void Under_legacy_naming_the_idempotency_400_and_422_are_documented_with_their_problems(string path)
    {
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var responses = Operation(document, path).GetProperty("responses");

        ProblemTitles(responses.GetProperty("400")).Should().Contain("Invalid idempotency key");
        ProblemTitles(responses.GetProperty("422")).Should().Contain("Idempotency key reused for a different request");
    }

    [Fact]
    public void Under_legacy_naming_the_stored_keys_400_and_422_are_the_idempotency_problems_alone()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var responses = Operation(document, StoredPath).GetProperty("responses");

        ProblemTitles(responses.GetProperty("400")).Should().Equal(PipelineHelpers.IdempotencyKeyInvalid.Title);
        ProblemTitles(responses.GetProperty("422")).Should().Equal(PipelineHelpers.IdempotencyKeyReused.Title);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void Under_default_naming_the_idempotency_400_and_422_are_problem_responses(string path)
    {
        using var document = Render(OpenApiSchemaNaming.Default);

        var responses = Operation(document, path).GetProperty("responses");

        foreach (var status in new[] { "400", "422" })
        {
            responses.GetProperty(status).GetProperty("content").EnumerateObject()
                .Should().ContainSingle(static content => content.Name == "application/problem+json", $"the {status} is a problem document");
        }
    }

    [Theory]
    [InlineData("/idempotency/keyed-widgets", OpenApiSchemaNaming.Default)]
    [InlineData("/idempotency/keyed-widgets", OpenApiSchemaNaming.Legacy)]
    [InlineData("/idempotency/forwarded-keyed-widgets", OpenApiSchemaNaming.Default)]
    [InlineData("/idempotency/forwarded-keyed-widgets", OpenApiSchemaNaming.Legacy)]
    public void An_IdempotencyKey_header_is_a_string_with_the_keys_bounds_and_pattern_under_every_naming(string path, OpenApiSchemaNaming naming)
    {
        // #250: Legacy naming writes no schema keywords for a string key's header, as legacy's document had none; the value
        // type is new, so its document carries the rules its parse enforces whatever the naming.
        using var document = Render(naming);

        var schema = Header(document, path).GetProperty("schema");

        schema.GetProperty("type").GetString().Should().Be("string");
        schema.TryGetProperty("format", out _).Should().BeFalse();
        schema.GetProperty("minLength").GetInt32().Should().Be(1);
        schema.GetProperty("maxLength").GetInt32().Should().Be(255);
        schema.GetProperty("pattern").GetString().Should().Be("^[ -~]*[!-~][ -~]*$");
    }

    [Fact]
    public void Under_legacy_naming_a_string_keys_header_is_still_written_without_bounds_or_a_pattern()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var schema = Header(document, StoredPath).GetProperty("schema");

        schema.TryGetProperty("minLength", out _).Should().BeFalse();
        schema.TryGetProperty("maxLength", out _).Should().BeFalse();
        schema.TryGetProperty("pattern", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("/idempotency/bounded-widgets", 16, 64)]
    [InlineData("/idempotency/loose-widgets", 1, 255)]
    public void A_key_with_lengths_of_its_own_is_documented_within_both_its_own_and_the_stores(string path, int minLength, int maxLength)
    {
        // The pipeline enforces both a key's own [StringLength] and the store's 1 to 255. The store's bounds used to replace
        // the key's own, so a client generated from the document sent keys the server refused.
        using var document = Render(OpenApiSchemaNaming.Default);

        var schema = Operation(document, path).GetProperty("parameters").EnumerateArray()
            .Single(static p => p.GetProperty("name").GetString() == "Idempotency-Key")
            .GetProperty("schema");

        schema.GetProperty("minLength").GetInt32().Should().Be(minLength);
        schema.GetProperty("maxLength").GetInt32().Should().Be(maxLength);
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void No_response_in_the_document_has_a_null_description(OpenApiSchemaNaming naming)
    {
        // OpenAPI 3 requires a response's description to be a string. Legacy naming used to write null where two of a
        // status's responses disagreed, which the idempotency 400 and 422 made more common (Signature365 #8054).
        using var document = Render(naming);

        var nulls = document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(static path => path.Value.EnumerateObject())
            .Where(static operation => operation.Value.ValueKind == JsonValueKind.Object)
            .SelectMany(static operation => operation.Value.TryGetProperty("responses", out var responses) ? responses.EnumerateObject() : [])
            .Where(static response => response.Value.GetProperty("description").ValueKind != JsonValueKind.String)
            .Select(static response => response.Name);

        nulls.Should().BeEmpty();
    }

    [Fact]
    public void Under_legacy_naming_a_400_with_its_own_problem_and_the_idempotency_problem_is_described_by_both()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var description = Operation(document, ForwardedPath).GetProperty("responses").GetProperty("400").GetProperty("description").GetString();

        description.Should().Contain("The widget's name must not be blank").And.Contain("Invalid idempotency key");
    }

    [Fact]
    public void Under_legacy_naming_a_validation_422_with_the_idempotency_problem_is_described_as_a_validation_failure()
    {
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var description = Operation(document, ForwardedPath).GetProperty("responses").GetProperty("422").GetProperty("description").GetString();

        description.Should().Be("Validation failure");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void Under_legacy_naming_the_idempotency_problems_examples_are_named_as_codes(string path)
    {
        // Signature365's client generator copies these keys into its error-code map, beside codes such as
        // quote_expiry_not_in_future. A key used to be made from the problem's RFC URL ("Https://tools.ietf.org/...").
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var responses = Operation(document, path).GetProperty("responses");

        ExampleKeys(responses.GetProperty("400")).Should().Contain("IdempotencyKeyInvalid");
        ExampleKeys(responses.GetProperty("422")).Should().Contain("IdempotencyKeyReused");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void Under_legacy_naming_the_idempotency_problems_types_are_snake_case_codes(string path)
    {
        // The type is a public contract, a snake_case code as Blueprint's security_failure and Signature365's own are.
        using var document = Render(OpenApiSchemaNaming.Legacy);

        var responses = Operation(document, path).GetProperty("responses");

        ExampleType(responses.GetProperty("400"), "IdempotencyKeyInvalid").Should().Be("idempotency_key_invalid").And.Be(PipelineHelpers.IdempotencyKeyInvalid.Type);
        ExampleType(responses.GetProperty("422"), "IdempotencyKeyReused").Should().Be("idempotency_key_reused").And.Be(PipelineHelpers.IdempotencyKeyReused.Type);
    }

    [Theory]
    [InlineData(OpenApiSchemaNaming.Default)]
    [InlineData(OpenApiSchemaNaming.Legacy)]
    public void A_422_that_is_a_validation_or_a_reused_key_problem_is_described_by_one_schema_both_bodies_match(OpenApiSchemaNaming naming)
    {
        // It used to be oneOf ValidationProblemDetails and ProblemDetails. Every problem body matches both, since errors is
        // optional, so no body matched exactly one branch. ValidationProblemDetails alone describes both bodies.
        using var document = Render(naming);

        var content = Operation(document, StoredPath).GetProperty("responses").GetProperty("422").GetProperty("content").EnumerateObject().Single();
        var schema = content.Value.GetProperty("schema");

        schema.TryGetProperty("oneOf", out _).Should().BeFalse();
        var reference = schema.GetProperty("$ref").GetString()!;
        reference.Should().EndWith("ValidationProblemDetails");

        var component = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty(reference.Split('/')[^1]);
        var required = component.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(static n => n.GetString()) : [];
        required.Should().NotContain("errors", "a reused-key problem has no errors, and must match the schema too");
    }

    private static string? ExampleType(JsonElement response, string key)
    {
        return response.GetProperty("content").EnumerateObject()
            .Select(content => content.Value.GetProperty("example").GetProperty(key).GetProperty("value").GetProperty("type").GetString())
            .Distinct()
            .Single();
    }

    private static IEnumerable<string> ExampleKeys(JsonElement response)
    {
        return response.GetProperty("content").EnumerateObject()
            .SelectMany(static content => content.Value.TryGetProperty("example", out var example)
                ? example.EnumerateObject().Select(static e => e.Name)
                : [])
            .Distinct();
    }

    private static JsonDocument Render(
        OpenApiSchemaNaming naming,
        IntegrationTestBlueprintApp? app = null,
        OpenApiRequiredProperties requiredProperties = OpenApiRequiredProperties.Declared)
    {
        var (_, rendered) = OpenApiDocumentEndpoint.Create(
            app ?? new IntegrationTestBlueprintApp(),
            new OpenApiInfoOptions { SchemaNaming = naming, RequiredProperties = requiredProperties });

        return JsonDocument.Parse(rendered.Json);
    }

    private static JsonElement Header(JsonDocument document, string path)
    {
        return Operation(document, path).GetProperty("parameters").EnumerateArray()
            .Single(static p => p.GetProperty("name").GetString() == "Idempotency-Key");
    }

    private static JsonElement Operation(JsonDocument document, string path)
    {
        var match = document.RootElement.GetProperty("paths").EnumerateObject()
            .Single(p => p.Name.EndsWith(path, StringComparison.Ordinal));

        return match.Value.GetProperty("post");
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

/// <summary>The upstream template service, as the gateway below forwards to it.</summary>
[BlueprintClient]
[BlueprintClientInclude(typeof(StartTemplateExportCommand))]
internal partial class IdempotencyGatewayTemplateApi;

/// <summary>Starts a template export upstream, whose operation holds the idempotency store.</summary>
[Expose<StartTemplateExportCommand>]
[AllowAnonymous]
[RootLink("/idempotency/gateway/template-export-jobs")]
[HttpPost]
public partial class ExposedIdempotentTemplateExportCommand : ICommand<ExportJobApiResource>;

/// <summary>Makes a widget by sending the request on, with its idempotency key, to an operation that stores the key.</summary>
[RootLink("/idempotency/forwarded-widgets")]
[HttpPost]
public partial class ForwardedIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>The operation's own 400, beside the idempotency 400 at the same status.</summary>
    public static readonly ApiExceptionFactory NameBlank = new("The widget's name must not be blank.", "widget_name_blank", 400);

    /// <summary>Gets or sets the client's idempotency key, which the forward sends on.</summary>
    [IdempotencyKey(Forwarded = true)]
    public string? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name, whose validation gives the operation a 422 of its own.</summary>
    [System.ComponentModel.DataAnnotations.Required]
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>Never: the document is all this fixture is for.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(ForwardedIdempotentWidgetCommand command)
    {
        throw new NotSupportedException();
    }
}

/// <summary>Makes a widget, forwarding a key declared as a non-nullable string, which is empty when no header is sent.</summary>
[RootLink("/idempotency/non-nullable-key-widgets")]
[HttpPost]
public partial class NonNullableKeyIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey(Forwarded = true)]
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>Never: the document is all this fixture is for.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(NonNullableKeyIdempotentWidgetCommand command)
    {
        throw new NotSupportedException();
    }
}

/// <summary>Makes a widget, forwarding a key whose own declared lengths are tighter than the store's 1 to 255.</summary>
[RootLink("/idempotency/bounded-widgets")]
[HttpPost]
public partial class BoundedKeyIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key, between 16 and 64 characters.</summary>
    [IdempotencyKey(Forwarded = true)]
    [System.ComponentModel.DataAnnotations.StringLength(64, MinimumLength = 16)]
    public string? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>Never: the document is all this fixture is for.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(BoundedKeyIdempotentWidgetCommand command)
    {
        throw new NotSupportedException();
    }
}

/// <summary>Makes a widget, forwarding a key whose own declared maximum is looser than the store's 255.</summary>
[RootLink("/idempotency/loose-widgets")]
[HttpPost]
public partial class LooseKeyIdempotentWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key.</summary>
    [IdempotencyKey(Forwarded = true)]
    [System.ComponentModel.DataAnnotations.MaxLength(1000)]
    public string? IdempotencyKey { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>Never: the document is all this fixture is for.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(LooseKeyIdempotentWidgetCommand command)
    {
        throw new NotSupportedException();
    }
}

/// <summary>Makes a widget by sending the request on, with a key the forward requires, to an operation that stores it.</summary>
[RootLink("/idempotency/forwarded-required-widgets")]
[HttpPost]
public partial class ForwardedRequiredKeyWidgetCommand : ICommand<OkResult<IdempotentWidgetApiResource>>
{
    /// <summary>Gets or sets the client's idempotency key, which a request must send and the forward sends on.</summary>
    [IdempotencyKey(Forwarded = true, Required = true)]
    public string? IdempotencyKey { get; set; }

    /// <summary>Gets or sets the widget's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Handles the command.</summary>
    /// <param name="command">The command.</param>
    /// <returns>Never: the forward is not what these fixtures prove.</returns>
    public static Task<OkResult<IdempotentWidgetApiResource>> HandleAsync(ForwardedRequiredKeyWidgetCommand command)
    {
        throw new NotSupportedException();
    }
}
