using System.Security.Claims;
using AwesomeAssertions;
using Blueprint.HttpClient;
using Blueprint.Idempotency;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.Testing.Tests;

/// <summary>
/// Issue #256: a forward sends a key derived from its caller's in the <c>Idempotency-Key</c> header, so what
/// <see cref="BlueprintClientStub{TClient}.Received{TOperation}"/> and <see cref="BlueprintClientStubRequest.Operation"/>
/// show for the operation's <c>[IdempotencyKey]</c> property is the key the upstream received, never the raw key a test
/// could otherwise assert and keep passing.
/// </summary>
public sealed class BlueprintClientStubIdempotencyKeyTests : IAsyncLifetime
{
    private static readonly Uri _registeredAddress = new("https://templates.example.test/api/");

    private readonly ServiceProvider _app = new ServiceCollection()
        .AddLogging()
        .AddBlueprintApi<SampleBlueprintApp, SampleBlueprintAppExecutor>()
        .BuildServiceProvider();

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this._app.DisposeAsync();
    }

    [Fact]
    public async Task A_forward_of_the_callers_key_shows_the_derived_key_it_sent()
    {
        // An [Expose] gateway whose inner operation has no key of its own sends its caller's key on, derived.
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);
        var inner = new StartTemplateExportCommand();

        await BlueprintClientTransport.Create<StubbedTemplatesApi>(provider)
            .ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(this.Serving("caller-key"), inner);

        AssertShowsSentKey(upstream, raw: "caller-key");
        inner.IdempotencyKey.Should().BeNull("the operation the forward was handed is left as it was built");
    }

    [Fact]
    public async Task A_forward_of_a_key_property_shows_the_derived_key_it_sent()
    {
        // An [Expose] gateway, or an [IdempotencyKey(Forwarded = true)] property, copies the caller's key into the inner
        // operation's key property, and the forward sends it derived.
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);
        var inner = new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("accept-quote-1") };

        await BlueprintClientTransport.Create<StubbedTemplatesApi>(provider)
            .ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(this.Serving("accept-quote-1"), inner);

        AssertShowsSentKey(upstream, raw: "accept-quote-1");
        inner.IdempotencyKey.Should().Be(IdempotencyKey.Parse("accept-quote-1"), "the operation the forward was handed is left as it was built");
    }

    [Fact]
    public async Task A_typed_client_call_that_forwards_its_callers_key_shows_the_derived_key_it_sent()
    {
        await using var provider = BuildProvider(out var upstream, forwardKeys: true);
        var context = this.Serving("caller-key");
        context.HttpContext!.Features.Set(context);
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context.HttpContext;

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(new StartTemplateExportCommand());

        AssertShowsSentKey(upstream, raw: "caller-key");
    }

    [Fact]
    public async Task A_call_with_its_own_key_shows_that_key_and_the_operation_it_was_handed()
    {
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);
        var command = new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("own-key") };

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(command);

        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle()
            .Which.Should().BeSameAs(command, "nothing differs from what was sent, so the operation is recorded as it was handed over");
        upstream.Requests.Should().ContainSingle().Which.Headers["Idempotency-Key"].Should().Equal("own-key");
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"\"")]
    [InlineData("   ")]
    public async Task A_call_that_overrides_its_key_with_an_empty_header_shows_none(string header)
    {
        // The host binds an empty key, bare or quoted, as no key, so the operation's own key is not what it receives; a
        // header of only spaces arrives empty, as HTTP drops the spaces around a header's value.
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);
        var command = new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("own-key") };

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(
            command,
            new CallOptions { ModifyRequest = request => request.Headers.TryAddWithoutValidation("Idempotency-Key", header) });

        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle().Which.IdempotencyKey.Should().BeNull();
        command.IdempotencyKey.Should().Be(IdempotencyKey.Parse("own-key"), "the operation the call was handed is left as it was built");
    }

    [Fact]
    public async Task A_call_that_overrides_its_key_with_two_values_shows_them_as_the_host_binds_them()
    {
        // HttpClient sends a custom header's values on one line, joined by ", ", and the host binds that line as the key.
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);
        var command = new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("own-key") };

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(
            command,
            new CallOptions { ModifyRequest = static request => request.Headers.TryAddWithoutValidation("Idempotency-Key", ["sent-1", "sent-2"]) });

        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle()
            .Which.IdempotencyKey.Should().Be(IdempotencyKey.Parse("sent-1, sent-2"));
    }

    [Fact]
    public async Task A_call_that_pads_its_key_with_spaces_shows_the_key_the_host_receives()
    {
        // HTTP drops the spaces around a header's value, so the host receives the key without them.
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(
            new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("own-key") },
            new CallOptions { ModifyRequest = static request => request.Headers.TryAddWithoutValidation("Idempotency-Key", "  sent-key \t") });

        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle()
            .Which.IdempotencyKey.Should().Be(IdempotencyKey.Parse("sent-key"));
    }

    [Fact]
    public async Task A_call_whose_header_is_not_a_key_shows_the_operation_as_built()
    {
        // Over 255 characters: the host refuses it with a 400, so no key the property could hold was received.
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);
        var command = new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("own-key") };

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(
            command,
            new CallOptions { ModifyRequest = static request => request.Headers.TryAddWithoutValidation("Idempotency-Key", new string('k', 256)) });

        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle().Which.Should().BeSameAs(command);
    }

    [Fact]
    public async Task A_call_with_no_key_shows_none()
    {
        await using var provider = BuildProvider(out var upstream, forwardKeys: false);

        await provider.GetRequiredService<IStubbedTemplatesApi>().StartTemplateExportAsync(new StartTemplateExportCommand());

        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle().Which.IdempotencyKey.Should().BeNull();
        upstream.Requests.Should().ContainSingle().Which.Headers.Should().NotContainKey("Idempotency-Key");
    }

    private static void AssertShowsSentKey(BlueprintClientStub<StubbedTemplatesApi> upstream, string raw)
    {
        var request = upstream.Requests.Should().ContainSingle().Subject;
        var sent = request.Headers["Idempotency-Key"].Should().ContainSingle().Subject;
        sent.Should().MatchRegex("^[0-9a-f]{64}$", "a forward sends its caller's key derived");

        var expected = IdempotencyKey.Parse(sent);
        upstream.Received<StartTemplateExportCommand>().Should().ContainSingle()
            .Which.IdempotencyKey.Should().Be(expected, "the raw key {0} is not what the upstream received", raw);
        request.Operation.Should().BeOfType<StartTemplateExportCommand>().Which.IdempotencyKey.Should().Be(expected);
    }

    private static ServiceProvider BuildProvider(out BlueprintClientStub<StubbedTemplatesApi> upstream, bool forwardKeys)
    {
        var services = new ServiceCollection();
        services.AddHttpContextAccessor();
        var client = services.AddBlueprintClient<IStubbedTemplatesApi, StubbedTemplatesApi>(static (_, client) => client.BaseAddress = _registeredAddress);

        if (forwardKeys)
        {
            client.ForwardIdempotencyKey();
        }

        upstream = services.StubBlueprintClient<StubbedTemplatesApi>();
        upstream.Respond<StartTemplateExportCommand>(static _ => new ExportJobApiResource { JobId = "job-1" });

        return services.BuildServiceProvider();
    }

    // The operation being served, for an authenticated caller whose request sent the key.
    private ApiOperationContext Serving(string key)
    {
        var app = this._app.GetRequiredService<SampleBlueprintApp>();
        var httpContext = new DefaultHttpContext { RequestServices = this._app };
        httpContext.Request.Headers["Idempotency-Key"] = key;

        return new ApiOperationContext(this._app, app, app.FindOperation(typeof(StartTemplateExportCommand)), CancellationToken.None)
        {
            HttpContext = httpContext,
            UserPrincipal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "caller-1")], authenticationType: "Bearer")),
        };
    }
}
