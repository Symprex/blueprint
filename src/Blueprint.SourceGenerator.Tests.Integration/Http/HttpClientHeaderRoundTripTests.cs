using System.Globalization;
using System.Net;
using AwesomeAssertions;
using Blueprint.HttpClient;
using Blueprint.Model;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// A <c>BlueprintHttpClient</c> call's <c>[FromHeader]</c> and <c>[FromCookie]</c> properties reach the host's generated
/// pipeline, and bind there to the values sent, whatever the sending machine's culture (Symprex/blueprint#120). The client's
/// request is handed to the real endpoint, and the endpoint's response back to the client.
/// </summary>
public sealed class HttpClientHeaderRoundTripTests
{
    [Fact]
    public async Task Header_and_cookie_properties_of_every_parsed_type_bind_to_the_values_sent_under_a_non_invariant_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

        try
        {
            var client = CreateClient();

            var echoed = await client.SendAsync<string>(new E2EHeaderEchoCommand
            {
                Amount = 1234.5m,
                At = new DateTimeOffset(2026, 12, 1, 9, 30, 15, TimeSpan.FromHours(1)),
                RequestedOn = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Unspecified),
                Mobile = true,
                Urgency = E2EUrgency.Urgent,
                Account = Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301"),
                Attempts = null,
                Booked = 0.25,
                DisplayName = "Ann Smith; Jr",
            });

            echoed.Should().Be("1234.5|2026-12-01T09:30:15.0000000+01:00|2026-11-30T00:00:00.0000000|True|Urgent|3f2504e0-4f89-11d3-9a0c-0305e82c3301|none|0.25|Ann Smith; Jr");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static BlueprintHttpClient<IntegrationTestBlueprintApp> CreateClient()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IntegrationTestBlueprintApp>()
            .AddSingleton<IntegrationTestBlueprintAppExecutor>()
            .AddSingleton<Blueprint.Authorization.IResourceAuthorizationProvider, PermitAllResourceAuthorizationProvider>()
            .BuildServiceProvider();

        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints.MapBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>("api/");

        var endpoint = endpoints.DataSources
            .SelectMany(static ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(static ep => ep.RoutePattern.RawText == "api/e2e/header-echo");

        var httpClient = new System.Net.Http.HttpClient(new PipelineHandler(endpoint, services)) { BaseAddress = new Uri("https://localhost/api/") };

        return new BlueprintHttpClient<IntegrationTestBlueprintApp>(httpClient, services.GetRequiredService<IntegrationTestBlueprintApp>());
    }

    /// <summary>
    /// Hands each request to one endpoint's request delegate, as Kestrel would, its headers, cookies and body included.
    /// </summary>
    private sealed class PipelineHandler(RouteEndpoint endpoint, IServiceProvider services) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var responseBody = new MemoryStream();
            var context = new DefaultHttpContext { RequestServices = services, Response = { Body = responseBody } };

            context.SetEndpoint(endpoint);
            context.Request.Method = request.Method.Method;
            context.Request.Path = request.RequestUri!.AbsolutePath;
            context.Request.QueryString = new QueryString(request.RequestUri.Query);

            foreach (var header in request.Headers)
            {
                context.Request.Headers[header.Key] = header.Value.ToArray();
            }

            if (request.Content is { } content)
            {
                foreach (var header in content.Headers)
                {
                    context.Request.Headers[header.Key] = header.Value.ToArray();
                }

                context.Request.Body = new MemoryStream(await content.ReadAsByteArrayAsync(cancellationToken));
            }

            await endpoint.RequestDelegate!(context);

            responseBody.Position = 0;

            var response = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = new StreamContent(responseBody), RequestMessage = request };
            response.Content.Headers.TryAddWithoutValidation("Content-Type", context.Response.ContentType);

            return response;
        }
    }

    private sealed class TestEndpointRouteBuilder(IServiceProvider serviceProvider) : IEndpointRouteBuilder
    {
        public ICollection<EndpointDataSource> DataSources { get; } = [];

        public IServiceProvider ServiceProvider { get; } = serviceProvider;

        public IApplicationBuilder CreateApplicationBuilder()
        {
            return new ApplicationBuilder(this.ServiceProvider);
        }
    }
}

/// <summary>
/// How urgently something is wanted, sent as a header by its name.
/// </summary>
public enum E2EUrgency
{
    /// <summary>Whenever is convenient.</summary>
    Routine,

    /// <summary>As soon as possible.</summary>
    Urgent,
}

/// <summary>
/// Echoes a value of each type a host parses from a header or a cookie, written with the invariant culture, so a round trip
/// can compare what the host bound with what the client sent.
/// </summary>
[Blueprint.Model.Attributes.AllowAnonymous]
[Blueprint.Model.Attributes.HttpPost]
[Blueprint.Model.Attributes.RootLink("/e2e/header-echo")]
public partial class E2EHeaderEchoCommand : ICommand<string>
{
    /// <summary>Gets or sets an amount.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-Amount")]
    public decimal Amount { get; set; }

    /// <summary>Gets or sets an instant with its offset.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-At")]
    public DateTimeOffset At { get; set; }

    /// <summary>Gets or sets a date of unspecified kind.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-Requested-On")]
    public DateTime RequestedOn { get; set; }

    /// <summary>Gets or sets a flag.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-Mobile")]
    public bool Mobile { get; set; }

    /// <summary>Gets or sets an enum.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-Urgency")]
    public E2EUrgency Urgency { get; set; }

    /// <summary>Gets or sets an identifier.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-Account")]
    public Guid Account { get; set; }

    /// <summary>Gets or sets an optional count, left out when null.</summary>
    [Blueprint.Model.Attributes.FromHeader("X-Attempts")]
    public int? Attempts { get; set; }

    /// <summary>Gets or sets a fraction, from a cookie.</summary>
    [Blueprint.Model.Attributes.FromCookie("booked")]
    public double Booked { get; set; }

    /// <summary>Gets or sets text with a space and a semicolon, from a cookie.</summary>
    [Blueprint.Model.Attributes.FromCookie("display-name")]
    public string? DisplayName { get; set; }

    /// <summary>Echoes the bound values, written with the invariant culture.</summary>
    /// <param name="command">The bound command.</param>
    /// <returns>The values, separated by <c>|</c>.</returns>
    public static Task<string> HandleAsync(E2EHeaderEchoCommand command)
    {
        return Task.FromResult(string.Join(
            "|",
            command.Amount.ToString(CultureInfo.InvariantCulture),
            command.At.ToString("O", CultureInfo.InvariantCulture),
            command.RequestedOn.ToString("O", CultureInfo.InvariantCulture),
            command.Mobile.ToString(CultureInfo.InvariantCulture),
            command.Urgency.ToString(),
            command.Account.ToString(),
            command.Attempts?.ToString(CultureInfo.InvariantCulture) ?? "none",
            command.Booked.ToString(CultureInfo.InvariantCulture),
            command.DisplayName));
    }
}
