using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Blueprint.EndToEnd.Tests.SampleSystem;

namespace Blueprint.EndToEnd.Tests;

/// <summary>
/// Issue #253: behind a gateway whose upstream credential authenticates every caller as one service identity, the inner app
/// scopes every caller's key to that identity. A key the inner command's own key property carried, from an
/// <c>[Expose&lt;TInner&gt;]</c> gateway or an <c>[IdempotencyKey(Forwarded = true)]</c> property, used to be sent raw, so two
/// users who chose one key shared a record, and the second was given the first one's job. The forward now sends it derived
/// from the caller, as it does the caller's key when no property carries one (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide keys).
/// </summary>
/// <remarks>
/// Both operations forward with <c>ServiceTokenCredentialStrategy</c>, and run through
/// <see cref="SampleSystemFixture.NativeGateway"/>, where the harness forwards nothing on the gateway's behalf.
/// </remarks>
[Collection(SampleSystemCollection.Name)]
public sealed class GatewayServiceIdentityKeyTests(SampleSystemFixture system)
{
    public static TheoryData<string> Paths => new()
    {
        { "gateway/service/templates/export-jobs" },
        { "gateway/service/templates/forwarded-export-jobs" },
    };

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Two_users_behind_one_service_identity_who_choose_one_key_start_a_job_each(string path)
    {
        using var alice = system.NativeGateway.CreateClient(this.CreateUserToken("alice"));
        using var bob = system.NativeGateway.CreateClient(this.CreateUserToken("bob"));
        var key = Guid.NewGuid().ToString("N");

        var fromAlice = await PostExportAsync(alice, path, key);
        var fromBob = await PostExportAsync(bob, path, key);

        fromBob.Should().NotBe(fromAlice, "a key is scoped to its caller, so another caller's key is never theirs");
        system.InnerRequests.LatestAuthorizationFor("/api/templates/export-jobs").Should().Be(
            $"Bearer {system.ServiceToken}",
            "the inner app sees both users as the gateway's one service identity");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_users_repeat_behind_one_service_identity_gets_their_first_job(string path)
    {
        using var alice = system.NativeGateway.CreateClient(this.CreateUserToken("alice"));
        var key = Guid.NewGuid().ToString("N");

        var first = await PostExportAsync(alice, path, key);
        var repeat = await PostExportAsync(alice, path, key);

        repeat.Should().Be(first, "a repeat of the same key by the same caller is answered from the inner app's record");
    }

    private static async Task<string> PostExportAsync(System.Net.Http.HttpClient caller, string path, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { nameFilter = "x" }) };
        request.Headers.Add("Idempotency-Key", key);

        using var response = await caller.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);

        using var body = JsonDocument.Parse(text);
        return body.RootElement.GetProperty("jobId").GetString()!;
    }

    private string CreateUserToken(string subject)
    {
        return system.Issuer.CreateToken([new Claim("sub", subject), .. SampleSystemFixture.TemplateScopes.Select(static s => new Claim("scope", s))]);
    }
}
