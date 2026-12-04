using System.Net;
using System.Text;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Sample.Gateway.Api;
using FluentAssertions;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// Issue #242: a forward that passes its context sends the idempotency key its caller sent on as the upstream request's
/// <c>Idempotency-Key</c>, with no key property on either operation to copy it through, so a gateway does not drop the key
/// an inner app's app-wide idempotency (<c>UseIdempotencyKeys()</c>) reads (ADR 0003, App-wide keys).
/// </summary>
public sealed class ForwardIdempotencyKeyTests : IAsyncLifetime
{
    private const string NoteJson = """{"tenantId":"tenant-1","text":"hello"}""";

    private readonly GatewayContextFactory _contexts = new();

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this._contexts.DisposeAsync();
    }

    [Fact]
    public async Task The_callers_Idempotency_Key_header_is_sent_on_for_an_inner_operation_with_no_key_property()
    {
        var sent = await this.ForwardNoteAsync(context => context.HttpContext!.Request.Headers["Idempotency-Key"] = "\"key-1\"");

        sent.Headers.GetValues("Idempotency-Key").Should().Equal("\"key-1\"");
    }

    [Fact]
    public async Task A_key_an_in_process_caller_set_on_the_context_is_sent_on_over_the_header()
    {
        var sent = await this.ForwardNoteAsync(context =>
        {
            context.HttpContext!.Request.Headers["Idempotency-Key"] = "from-header";
            context.IdempotencyKey = "from-context";
        });

        sent.Headers.GetValues("Idempotency-Key").Should().Equal("from-context");
    }

    [Fact]
    public async Task A_caller_with_no_key_sends_none()
    {
        var sent = await this.ForwardNoteAsync(static _ => { });

        sent.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_nested_forward_does_not_send_the_roots_key_on()
    {
        // A nested context shares its root's HttpContext. Its forward used to read the root's header, so a root that forwarded
        // two nested actions sent one key for both, and the second was replayed or refused with a 422.
        var sent = await this.ForwardNoteAsync(
            static context => context.HttpContext!.Request.Headers["Idempotency-Key"] = "root-key",
            nested: true);

        sent.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_key_set_on_a_nested_context_is_sent_on()
    {
        var sent = await this.ForwardNoteAsync(
            static context => context.HttpContext!.Request.Headers["Idempotency-Key"] = "root-key",
            nested: true,
            configureNested: static nested => nested.IdempotencyKey = "nested-key");

        sent.Headers.GetValues("Idempotency-Key").Should().Equal("nested-key");
    }

    [Fact]
    public async Task A_second_forward_of_the_same_inner_operation_sends_a_key_of_its_own()
    {
        // Both forwards used to send the caller's key, so the inner app took the second for a repeat of the first: replayed
        // when the two were alike, refused with a 422 when not. The first still sends the caller's key as it came, and a retry
        // of the caller's request, forwarding in the same order, sends the same keys again.
        var sent = new List<HttpRequestMessage>();
        var client = CreateClient(request =>
        {
            sent.Add(request);

            return Json(request.RequestUri!.AbsolutePath.Contains("note", StringComparison.OrdinalIgnoreCase) ? NoteJson : """{"jobId":"job-1"}""");
        });
        var context = this._contexts.For<AddGatewayTenantNoteCommand>();
        context.HttpContext!.Request.Headers["Idempotency-Key"] = "\"key-1\"";

        await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(context, new AddTenantNoteCommand { TenantId = "tenant-1", Text = "first" });
        await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(context, new AddTenantNoteCommand { TenantId = "tenant-1", Text = "second" });
        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(context, new StartTemplateExportCommand { NameFilter = "x" });

        sent.Select(static request => request.Headers.GetValues("Idempotency-Key").Single())
            .Should().Equal("\"key-1\"", "key-1:2", "\"key-1\"");
    }

    [Fact]
    public async Task A_key_ModifyRequest_set_is_kept_over_the_callers()
    {
        var sent = await this.ForwardNoteAsync(
            static context => context.HttpContext!.Request.Headers["Idempotency-Key"] = "from-caller",
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Idempotency-Key", "from-options") });

        sent.Headers.GetValues("Idempotency-Key").Should().Equal("from-options");
    }

    [Fact]
    public async Task The_inner_operations_own_key_property_is_sent_once_over_the_callers()
    {
        HttpRequestMessage? sent = null;
        var client = CreateClient(request =>
        {
            sent = request;

            return Json("""{"jobId":"job-1"}""");
        });
        var context = this._contexts.For<StartGatewayTemplateExportCommand>();
        context.HttpContext!.Request.Headers["Idempotency-Key"] = "from-caller";

        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(
            context,
            new StartTemplateExportCommand { IdempotencyKey = "own-key", NameFilter = "x" });

        sent!.Headers.GetValues("Idempotency-Key").Should().Equal("own-key");
    }

    private static BlueprintHttpClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        return new BlueprintHttpClient(new System.Net.Http.HttpClient(new FakeHttpHandler(handler))
        {
            BaseAddress = new Uri("https://upstream.example/api/"),
        });
    }

    private static HttpResponseMessage Json(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private async Task<HttpRequestMessage> ForwardNoteAsync(
        Action<Blueprint.Runtime.Exec.ApiOperationContext> configure,
        CallOptions? options = null,
        bool nested = false,
        Action<Blueprint.Runtime.Exec.ApiOperationContext>? configureNested = null)
    {
        HttpRequestMessage? sent = null;
        var client = CreateClient(request =>
        {
            sent = request;

            return Json(NoteJson);
        });
        var context = this._contexts.For<AddGatewayTenantNoteCommand>();
        configure(context);

        if (nested)
        {
            context = context.CreateNested(new AddGatewayTenantNoteCommand());
            configureNested?.Invoke(context);
        }

        await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(
            context,
            new AddTenantNoteCommand { TenantId = "tenant-1", Text = "hello" },
            options);

        return sent!;
    }
}
