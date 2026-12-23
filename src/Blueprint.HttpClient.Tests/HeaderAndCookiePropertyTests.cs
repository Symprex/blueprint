using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.SourceGenerator.Sample.Contract.Api;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// Every way of sending an operation sends its <c>[FromHeader]</c> properties as request headers and its <c>[FromCookie]</c>
/// properties as one <c>Cookie</c> header, under the names the host binds them by (Symprex/blueprint#120). They used to be
/// sent nowhere, so a caller had to add each one in a <c>ModifyRequest</c> hook.
/// </summary>
public sealed class HeaderAndCookiePropertyTests : IClassFixture<SampleAppFixture>
{
    private static readonly Uri _baseAddress = new("https://localhost/api/");

    private readonly SampleAppFixture _fixture;

    public HeaderAndCookiePropertyTests(SampleAppFixture fixture)
    {
        this._fixture = fixture;
    }

    [Fact]
    public async Task An_app_client_sends_a_GETs_header_and_cookie_properties_as_a_header_and_a_cookie_and_not_in_its_query()
    {
        var sent = await this.CaptureAppAsync(client => client.SendAsync<JsonElement>(new SearchTemplatesQuery
        {
            Q = "hello",
            Page = 1,
            PageSize = 10,
            CorrelationId = "corr-42",
            PreferredLocale = "en-GB",
        }));

        HeaderValues(sent, "X-Correlation-Id").Should().Equal("corr-42");
        HeaderValues(sent, "Cookie").Should().Equal("pref-locale=en-GB");
        sent.RequestUri!.Query.Should().NotContain("corr-42").And.NotContain("en-GB");
    }

    [Fact]
    public async Task An_app_client_sends_an_idempotency_key_as_its_header_and_leaves_it_in_the_body()
    {
        string? body = null;
        var sent = await this.CaptureAppAsync(
            client => client.SendAsync<JsonElement>(new StartTemplateExportCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), NameFilter = "x" }),
            request => body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());

        HeaderValues(sent, "Idempotency-Key").Should().Equal("key-1");

        // The whole operation is still the body, as it always was: a Blueprint host reads the property from the header alone.
        using var json = JsonDocument.Parse(body!);
        json.RootElement.GetProperty("idempotencyKey").GetString().Should().Be("key-1");
    }

    [Fact]
    public async Task A_null_header_or_cookie_property_is_not_sent()
    {
        var sent = await this.CaptureAppAsync(client => client.SendAsync<JsonElement>(new SearchTemplatesQuery { Q = "hello", Page = 1, PageSize = 10 }));

        sent.Headers.Contains("X-Correlation-Id").Should().BeFalse();
        sent.Headers.Contains("Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task A_header_that_ModifyRequest_sets_is_sent_instead_of_the_property_and_only_once()
    {
        // A consuming app's PortalApi hooks Headers.Add the key themselves; the client adding its own as well would send two.
        var sent = await this.CaptureAppAsync(client => client.SendAsync<JsonElement>(
            new StartTemplateExportCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("from-operation") },
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Idempotency-Key", "from-hook") }));

        HeaderValues(sent, "Idempotency-Key").Should().Equal("from-hook");
    }

    [Fact]
    public async Task A_cookie_that_ModifyRequest_adds_is_merged_with_the_operations_into_one_cookie_header()
    {
        var sent = await this.CaptureAppAsync(client => client.SendAsync<JsonElement>(
            new SearchTemplatesQuery { Q = "hello", Page = 1, PageSize = 10, PreferredLocale = "en-GB" },
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Cookie", "session=abc") }));

        HeaderValues(sent, "Cookie").Should().Equal("session=abc; pref-locale=en-GB");
    }

    [Fact]
    public async Task A_cookie_of_the_same_name_that_ModifyRequest_adds_is_sent_instead_of_the_property()
    {
        var sent = await this.CaptureAppAsync(client => client.SendAsync<JsonElement>(
            new SearchTemplatesQuery { Q = "hello", Page = 1, PageSize = 10, PreferredLocale = "en-GB" },
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Cookie", "session=abc; pref-locale=fr-FR") }));

        HeaderValues(sent, "Cookie").Should().Equal("session=abc; pref-locale=fr-FR");
    }

    [Fact]
    public async Task A_typed_client_sends_header_and_cookie_properties()
    {
        HttpRequestMessage? sent = null;
        var api = new SampleContractApi(CreateTransport(request => sent = request));

        await api.SearchTemplatesAsync(new SearchTemplatesQuery { Q = "hello", Page = 1, PageSize = 10, CorrelationId = "corr-7", PreferredLocale = "de-DE" });

        HeaderValues(sent!, "X-Correlation-Id").Should().Equal("corr-7");
        HeaderValues(sent!, "Cookie").Should().Equal("pref-locale=de-DE");
        sent!.RequestUri!.Query.Should().NotContain("corr-7").And.NotContain("de-DE");
    }

    [Fact]
    public async Task A_typed_client_writes_each_value_as_the_host_parses_it_whatever_the_current_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

        try
        {
            HttpRequestMessage? sent = null;
            var api = new LocalOperationsApi(CreateTransport(request => sent = request));

            await api.ScheduleCallbackAsync(new ScheduleCallbackCommand
            {
                Amount = 1234.5m,
                At = new DateTimeOffset(2026, 12, 1, 9, 30, 15, TimeSpan.FromHours(1)),
                RequestedOn = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Unspecified),
                Mobile = true,
                Urgency = CallbackUrgency.Urgent,
                Account = Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301"),
                Attempts = null,
                Booked = 0.25,
                DisplayName = "Ann Smith; Jr",
            });

            HeaderValues(sent!, "X-Amount").Should().Equal("1234.5");
            HeaderValues(sent!, "X-At").Should().Equal("2026-12-01T09:30:15.0000000+01:00");
            HeaderValues(sent!, "X-Requested-On").Should().Equal("2026-11-30T00:00:00.0000000");
            HeaderValues(sent!, "X-Mobile").Should().Equal("true");
            HeaderValues(sent!, "X-Urgency").Should().Equal("Urgent");
            HeaderValues(sent!, "X-Account").Should().Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301");
            sent!.Headers.Contains("X-Attempts").Should().BeFalse("a null value is not sent");
            HeaderValues(sent!, "Cookie").Should().Equal("booked=0.25; display-name=Ann%20Smith%3B%20Jr");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task A_typed_clients_hook_that_adds_the_header_itself_still_sends_it_once()
    {
        HttpRequestMessage? sent = null;
        var api = new RegionalOperationsApi(CreateTransport(request => sent = request), new RegionEndpoints());

        await api.SignupTenantAsync(new SignupTenantCommand { IdempotencyKey = "signup-1" });

        HeaderValues(sent!, "Idempotency-Key").Should().Equal("signup-1");
    }

    [Fact]
    public async Task A_forward_sends_the_inner_operations_header_properties()
    {
        HttpRequestMessage? sent = null;
        var client = CreateTransport(request => sent = request);

        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(new StartTemplateExportCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("forwarded-1") });

        HeaderValues(sent!, "Idempotency-Key").Should().Equal("forwarded-1");
    }

    [Fact]
    public void A_request_built_to_be_sent_raw_carries_the_header_and_cookie_properties()
    {
        var client = CreateTransport(static _ => { });

        using var request = client.CreateRequest(HttpMethod.Post, "/templates/export-jobs", new StartTemplateExportCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("raw-1") });

        HeaderValues(request, "Idempotency-Key").Should().Equal("raw-1");
    }

    private static string[] HeaderValues(HttpRequestMessage request, string name)
    {
        return request.Headers.TryGetValues(name, out var values) ? values.ToArray() : [];
    }

    private static BlueprintHttpClient CreateTransport(Action<HttpRequestMessage> capture)
    {
        return new BlueprintHttpClient(new System.Net.Http.HttpClient(new FakeHttpHandler(request =>
        {
            capture(request);

            return Ok(request);
        }))
        {
            BaseAddress = _baseAddress,
        });
    }

    private static HttpResponseMessage Ok(HttpRequestMessage request)
    {
        var json = request.Method == HttpMethod.Get ? "[]" : request.RequestUri!.AbsolutePath.EndsWith("/export-jobs", StringComparison.Ordinal)
            ? """{"jobId":"j-1","estimatedSeconds":30}"""
            : "\"ok\"";

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private async Task<HttpRequestMessage> CaptureAppAsync(Func<BlueprintHttpClient<SourceGenerator.Sample.SampleBlueprintApp>, Task> send, Action<HttpRequestMessage>? read = null)
    {
        HttpRequestMessage? sent = null;
        var client = this._fixture.CreateClient(new FakeHttpHandler(request =>
        {
            sent = request;
            read?.Invoke(request);

            return Ok(request);
        }));

        await send(client);

        return sent!;
    }
}
