using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Blueprint.EndToEnd.Tests.SampleSystem;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// D11's binding tiers on real Kestrel (Symprex/blueprint#66). The sample gateway's assembly declares
/// <c>[GatewayBind("TenantId", FromClaim = "tenant_id")]</c>, and the inner service's <c>TenantIsolationApiAuthoriser</c>
/// refuses a <c>TenantId</c> other than the caller's <c>account_id</c>, so a tenant that came from anywhere but the
/// expected claim is refused upstream as well as echoed back wrong.
/// </summary>
[Collection(SampleSystemCollection.Name)]
public sealed class GatewayBindingTests(SampleSystemFixture system)
{
    [Fact]
    public async Task The_inner_op_receives_the_tenant_from_the_callers_claim()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-a", accountId: "tenant-a"));

        var note = await PostNoteAsync(caller, "gateway/tenant-notes", new { text = "Hello" });

        note.GetProperty("tenantId").GetString().Should().Be("tenant-a");
        note.GetProperty("text").GetString().Should().Be("Hello");
    }

    [Fact]
    public async Task A_tenant_the_caller_sends_in_the_body_is_ignored()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-b", accountId: "tenant-b"));

        var note = await PostNoteAsync(caller, "gateway/tenant-notes", new { text = "Hello", tenantId = "intruder" });

        note.GetProperty("tenantId").GetString().Should().Be("tenant-b");
    }

    [Fact]
    public async Task A_tenant_the_caller_sends_in_the_query_string_is_ignored()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-c", accountId: "tenant-c"));

        var note = await PostNoteAsync(caller, "gateway/tenant-notes?tenantId=intruder", new { text = "Hello" });

        note.GetProperty("tenantId").GetString().Should().Be("tenant-c");
    }

    [Fact]
    public async Task A_caller_without_the_claim_is_refused_by_the_gateway()
    {
        using var caller = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await caller.PostAsJsonAsync("gateway/tenant-notes", new { text = "Hello", tenantId = "default-account" });

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, text);
        text.Should().Contain("tenant_id");
    }

    [Fact]
    public async Task The_op_tier_binding_beats_the_app_tier_binding()
    {
        // The app tier would send tenant-app, which the inner service refuses for account tenant-op.
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-app", accountId: "tenant-op"));

        var note = await PostNoteAsync(caller, "gateway/partner-notes", new { text = "Hello" });

        note.GetProperty("tenantId").GetString().Should().Be("tenant-op");
    }

    [Fact]
    public async Task A_gateway_declaration_of_another_type_reaches_the_inner_route_through_OnMap()
    {
        // Symprex/blueprint#187: the gateway's TenantId is a GatewayTenantKey read from its own route, the inner one a
        // string in the inner route, /tenants/{TenantId}/notes. [Hide] beside the declaration used to be BPGW021, so OnMap
        // had no accepted way to convert one into the other. The inner service refuses any tenant but the caller's account,
        // so the note coming back proves the URL the forward sent carried the converted value.
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-app", accountId: "tenant-k"));

        var note = await PostNoteAsync(caller, "gateway/keyed-tenants/tk_tenant-k/notes", new { text = "Hello" });

        note.GetProperty("tenantId").GetString().Should().Be("tenant-k");
        note.GetProperty("text").GetString().Should().Be("Hello");
    }

    [Fact]
    public async Task A_fixed_value_replaces_the_callers_and_a_hidden_property_stays_unset()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-d", accountId: "tenant-d"));

        var note = await PostNoteAsync(caller, "gateway/partner-notes", new { text = "Hello", source = "caller", internalNote = "from caller" });

        note.GetProperty("source").GetString().Should().Be("partner-portal");
        note.TryGetProperty("internalNote", out var internalNote).Should().BeTrue();
        internalNote.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task The_map_hook_changes_the_inner_op_before_it_is_sent()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-e", accountId: "tenant-e"));

        var note = await PostNoteAsync(caller, "gateway/partner-notes", new { text = "  padded  " });

        note.GetProperty("text").GetString().Should().Be("padded");
    }

    [Fact]
    public async Task The_map_hook_can_refuse_the_call()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-f", accountId: "tenant-f"));

        var response = await caller.PostAsJsonAsync("gateway/partner-notes", new { text = " blocked " });

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, text);
        text.Should().Contain("Partners may not send this note.");
    }

    [Fact]
    public async Task A_required_inner_property_the_map_hook_fills_reaches_the_inner_op()
    {
        // The inner tenant isolation refuses any TenantId but the caller's account, so a 200 means the hook's value arrived.
        var id = await system.SeedTemplateAsync("Workspace template");
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-alpha", accountId: "tenant-alpha"));

        var response = await caller.GetAsync($"gateway/workspaces/alpha/templates/{id}");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        text.Should().Contain(id);
    }

    [Fact]
    public async Task A_Required_inner_property_the_map_hook_fills_reaches_the_inner_op()
    {
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-g", accountId: "tenant-g"));

        var note = await PostNoteAsync(caller, "gateway/canned-notes", new { kind = "welcome", text = "from caller" });

        note.GetProperty("tenantId").GetString().Should().Be("tenant-g");
        note.GetProperty("text").GetString().Should().Be("Welcome aboard.");
    }

    [Fact]
    public async Task A_required_inner_property_the_map_hook_leaves_null_is_never_sent()
    {
        // Sent, the null text would come back as the inner service's 422; the forward refuses it before that.
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-h", accountId: "tenant-h"));

        var response = await caller.PostAsJsonAsync("gateway/canned-notes", new { kind = "unknown" });

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, text);
    }

    [Fact]
    public async Task A_required_inner_property_the_map_hook_fills_is_absent_from_the_gateways_OpenAPI()
    {
        using var gateway = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await gateway.GetAsync("gateway/.blueprint/openapi.json");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);

        FindRequestProperties(document, "/workspaces/{workspace}/templates/{id}", "get")
            .Select(static p => p.ToLowerInvariant()).Should().BeEquivalentTo("workspace", "id");
        FindRequestProperties(document, "/canned-notes").Should().BeEquivalentTo("kind", "source", "internalNote");
    }

    [Fact]
    public async Task Bound_and_hidden_properties_are_absent_from_the_gateways_OpenAPI()
    {
        using var gateway = system.Gateway.CreateClient(system.CreateCallerToken());

        var response = await gateway.GetAsync("gateway/.blueprint/openapi.json");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);

        var tenantNote = FindRequestProperties(document, "/tenant-notes");
        tenantNote.Should().Contain(["text", "source", "internalNote"]).And.NotContain(p => p.Equals("tenantId", StringComparison.OrdinalIgnoreCase));

        var partnerNote = FindRequestProperties(document, "/partner-notes");
        partnerNote.Should().Equal("text");
    }

    [Fact]
    public async Task An_exposed_command_with_no_key_property_sends_the_callers_idempotency_key_on_to_the_inner_apps_app_wide_key()
    {
        // #242: neither AddGatewayTenantNoteCommand nor AddTenantNoteCommand declares a key. The gateway's forward sends the
        // caller's Idempotency-Key header on, and the inner app, which opts in with UseIdempotencyKeys(), records the first
        // answer under it and replays it for the repeat.
        using var caller = system.Gateway.CreateClient(this.CreateToken(tenantId: "tenant-idem", accountId: "tenant-idem"));
        var key = Guid.NewGuid().ToString("N");
        var records = system.Inner.Services.GetRequiredService<Blueprint.Testing.InMemoryIdempotencyRecords>();

        // The forward sends a key derived from the caller's, so the record is counted rather than looked up by key.
        int NoteRecords() => records.Committed.Count(static record => record.Id.StartsWith("Blueprint.SourceGenerator.Sample.Contract.Api.AddTenantNoteCommand/", StringComparison.Ordinal));
        var before = NoteRecords();

        var first = await PostNoteAsync(caller, "gateway/tenant-notes", new { text = "Hello" }, key);
        var afterFirst = NoteRecords();
        var repeat = await PostNoteAsync(caller, "gateway/tenant-notes", new { text = "Hello" }, key);

        repeat.GetRawText().Should().Be(first.GetRawText());
        afterFirst.Should().Be(before + 1, "the inner app records the first answer");
        NoteRecords().Should().Be(afterFirst, "the repeat is replayed, not run and recorded again");

        var changed = await caller.SendAsync(new HttpRequestMessage(HttpMethod.Post, "gateway/tenant-notes")
        {
            Content = JsonContent.Create(new { text = "Changed" }),
            Headers = { { "Idempotency-Key", key } },
        });
        changed.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "the inner app refuses the key reused for a different request, and the gateway passes it back");
    }

    private static async Task<JsonElement> PostNoteAsync(System.Net.Http.HttpClient caller, string path, object body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);

        using var response = await caller.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> PostNoteAsync(System.Net.Http.HttpClient caller, string path, object body)
    {
        var response = await caller.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Gets the names of an operation's request properties from the OpenAPI document: its parameters and the properties
    /// of its request body's schema, following a <c>$ref</c> into the components.
    /// </summary>
    private static List<string> FindRequestProperties(JsonDocument document, string path, string method = "post")
    {
        var paths = document.RootElement.GetProperty("paths");
        var name = paths.EnumerateObject().Select(static p => p.Name)
            .Should().ContainSingle(n => string.Equals(n, path, StringComparison.OrdinalIgnoreCase), document.RootElement.GetRawText()).Which;
        var operation = paths.GetProperty(name).GetProperty(method);

        var names = new List<string>();
        if (operation.TryGetProperty("parameters", out var parameters))
        {
            names.AddRange(parameters.EnumerateArray().Select(static p => p.GetProperty("name").GetString()!));
        }

        if (operation.TryGetProperty("requestBody", out var requestBody))
        {
            var schema = requestBody.GetProperty("content").EnumerateObject().First().Value.GetProperty("schema");
            if (schema.TryGetProperty("$ref", out var reference))
            {
                schema = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty(reference.GetString()!.Split('/')[^1]);
            }

            names.AddRange(schema.GetProperty("properties").EnumerateObject().Select(static p => p.Name));
        }

        return names;
    }

    private string CreateToken(string tenantId, string accountId)
    {
        return system.Issuer.CreateToken(
        [
            new Claim("sub", "e2e-user"),
            new Claim("tenant_id", tenantId),
            new Claim("account_id", accountId),
            .. SampleSystemFixture.TemplateScopes.Select(static s => new Claim("scope", s)),
        ]);
    }
}
