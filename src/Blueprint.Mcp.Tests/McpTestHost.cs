using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using Blueprint.Authorization;
using Blueprint.Mcp.Tests.App;
using Blueprint.Model;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Sample;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace Blueprint.Mcp.Tests;

/// <summary>
/// The test app's API at <c>api/</c> and its tools at <c>api/mcp</c>, on Kestrel at a free local port, behind a default
/// authentication scheme that signs a caller in with the roles its <c>Authorization: Roles …</c> header names: the one
/// header a tool call carries to the operation's request.
/// </summary>
/// <remarks>
/// <see cref="PolicyGuardedMcpQuery"/>'s endpoint requires the <see cref="AdminPolicy"/> policy, which only the
/// <c>Admin</c> role satisfies; Blueprint itself lets anyone run it.
/// </remarks>
internal sealed class McpTestHost : IAsyncDisposable
{

    /// <summary>The ASP.NET Core policy guarding <see cref="PolicyGuardedMcpQuery"/>'s endpoint.</summary>
    public const string AdminPolicy = "Admin";

    /// <summary>
    /// A scheme no request is authenticated with by default, which signs a caller in with the roles its
    /// <c>Authorization: Named …</c> header names.
    /// </summary>
    public const string AuthorizationRolesScheme = "AuthorizationRoles";

    /// <summary>
    /// A scheme no request is authenticated with by default, which signs a caller in with the roles its
    /// <see cref="McpOnlyRolesHeader"/> header names: a header a tool call does not carry to the operation's request.
    /// </summary>
    public const string McpOnlyScheme = "McpOnly";

    /// <summary>The header <see cref="McpOnlyScheme"/> reads.</summary>
    public const string McpOnlyRolesHeader = "X-Mcp-Roles";

    /// <summary>The header naming the subject of the client certificate the host gives a request's connection.</summary>
    public const string ClientCertificateHeader = "X-Client-Certificate";

    private const string SchemeName = "Test";

    private readonly WebApplication _app;

    private McpTestHost(WebApplication app, Uri baseAddress)
    {
        this._app = app;
        this.BaseAddress = baseAddress;
    }

    /// <summary>Gets the host's address.</summary>
    public Uri BaseAddress { get; }

    /// <summary>Gets the host's services.</summary>
    public IServiceProvider Services => this._app.Services;

    /// <summary>
    /// Starts the host.
    /// </summary>
    /// <param name="renderOnFirstRequest">
    /// Whether <see cref="BlueprintHttpOptions.RenderOpenApiDocumentOnFirstRequest"/> defers the documents and tools.
    /// </param>
    /// <param name="mapSampleApp">
    /// Whether the sample app's API (<c>sample/</c>) and tools (<c>sample/mcp</c>) are mapped after the test app's.
    /// </param>
    /// <param name="mapAdminCopy">
    /// Whether the test app's API is mapped a second time, at <c>admin/</c> with every endpoint requiring
    /// <see cref="AdminPolicy"/>, with its own tools at <c>admin/mcp</c>.
    /// </param>
    /// <param name="adminFallback">
    /// Whether <see cref="AdminPolicy"/>'s requirement is the fallback policy, which an endpoint without authorisation
    /// metadata of its own requires, while the tools at <c>api/mcp</c> require only an authenticated caller.
    /// </param>
    /// <param name="mapGrouped">
    /// Whether the test app's API and tools are mapped a second time, at <c>grouped/api/</c> and
    /// <c>grouped/api/mcp</c>, in a route group requiring <see cref="AdminPolicy"/>, the tools allowing anyone.
    /// </param>
    /// <param name="mapTenantGroup">
    /// Whether the test app's API and tools are mapped a second time, at <c>tenants/{TenantId}/api/</c> and
    /// <c>tenants/{TenantId}/api/mcp</c>, in a route group whose prefix has a route value of its own.
    /// </param>
    /// <param name="mapSampleAppBetween">
    /// Whether the sample app's API is mapped between the test app's API and its tools, so that the API mapped last
    /// before <c>MapBlueprintMcp</c> is another app's.
    /// </param>
    /// <param name="rateLimitLowerCase">
    /// Whether <see cref="App.Lower.GetfooMcpQuery"/>'s endpoint requires the <c>api</c> rate-limiting policy, which allows
    /// one request a minute.
    /// </param>
    /// <param name="hostRestrictUpperCase">
    /// Whether <see cref="App.Upper.GetFooMcpQuery"/>'s endpoint requires the host <c>admin.example.test</c>, which no
    /// request to the test host has.
    /// </param>
    /// <param name="mcpOnlyScheme">
    /// Whether the tools at <c>api/mcp</c> require a caller <see cref="McpOnlyScheme"/> signs in, a scheme the API's
    /// endpoints do not use.
    /// </param>
    /// <param name="endpointResourceUpperCase">
    /// Whether <see cref="App.Upper.GetFooMcpQuery"/>'s endpoint requires <see cref="EndpointResourceRequirement"/>, which
    /// only a handler given the endpoint as its resource satisfies.
    /// </param>
    /// <param name="authenticateBeforeRouting">
    /// Whether the host authenticates before it routes, so its route constraints read the signed-in user.
    /// </param>
    /// <param name="globalLimiterPerPath">
    /// Whether the host has a global rate limiter allowing one request a minute to each path, from which the MCP endpoint
    /// and <see cref="ClientCertificateMcpQuery"/>'s endpoint are exempt (<c>DisableRateLimiting</c>).
    /// </param>
    /// <param name="globalConcurrencyLimiter">
    /// Whether the host has a global rate limiter allowing one request at a time, and one more queued, across every path,
    /// from which the MCP endpoint is not exempt.
    /// </param>
    /// <param name="tenantMiddleware">
    /// Whether the host's middleware sets the request's <see cref="CurrentTenant"/> to the signed-in caller's roles once it
    /// is authenticated, and the tools at <c>api/mcp</c> run the same middleware on each operation's request.
    /// </param>
    /// <returns>The started host.</returns>
    public static async Task<McpTestHost> StartAsync(
        bool renderOnFirstRequest = false,
        bool mapSampleApp = false,
        bool mapAdminCopy = false,
        bool adminFallback = false,
        bool mapGrouped = false,
        bool mapTenantGroup = false,
        bool mapSampleAppBetween = false,
        bool rateLimitLowerCase = false,
        bool hostRestrictUpperCase = false,
        bool mcpOnlyScheme = false,
        bool endpointResourceUpperCase = false,
        bool authenticateBeforeRouting = false,
        bool globalLimiterPerPath = false,
        bool globalConcurrencyLimiter = false,
        bool tenantMiddleware = false)
    {
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.AddBlueprintApi<McpTestBlueprintApp, McpTestBlueprintAppExecutor>();
        builder.Services.Configure<RouteOptions>(o =>
        {
            o.SetParameterPolicy<GetOnlyRouteConstraint>("getonly");
            o.SetParameterPolicy<LoopbackOnlyRouteConstraint>("loopbackonly");
            o.SetParameterPolicy<SignedInOnlyRouteConstraint>("signedinonly");
        });
        builder.Services.Configure<BlueprintHttpOptions>(o => o.RenderOpenApiDocumentOnFirstRequest = renderOnFirstRequest);
        builder.Services.AddAuthentication(SchemeName)
            .AddScheme<HeaderRolesOptions, HeaderRolesAuthenticationHandler>(SchemeName, static o => o.Prefix = "Roles ")
            .AddScheme<HeaderRolesOptions, HeaderRolesAuthenticationHandler>(AuthorizationRolesScheme, static o => o.Prefix = "Named ")
            .AddScheme<HeaderRolesOptions, HeaderRolesAuthenticationHandler>(McpOnlyScheme, static o => o.Header = McpOnlyRolesHeader);
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy(AdminPolicy, p => p.RequireRole("Admin"));

            if (adminFallback)
            {
                o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireRole("Admin").Build();
            }
        });
        builder.Services.AddSingleton<IAuthorizationHandler, EndpointResourceHandler>();
        builder.Services.AddSingleton<ResponseCallbackProbe>();
        builder.Services.AddSingleton<AmbientContextProbe>();
        builder.Services.AddScoped<CurrentTenant>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddBlueprintMcp();
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddFixedWindowLimiter("api", w =>
            {
                w.PermitLimit = 1;
                w.Window = TimeSpan.FromMinutes(1);
            });

            if (globalLimiterPerPath)
            {
                o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(static context =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        context.Request.Path.Value ?? string.Empty,
                        static _ => new FixedWindowRateLimiterOptions { PermitLimit = 1, Window = TimeSpan.FromMinutes(1) }));
            }

            if (globalConcurrencyLimiter)
            {
                o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(static _ =>
                    RateLimitPartition.GetConcurrencyLimiter(
                        "everyone",
                        static _ => new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 1 }));
            }
        });

        if (mapSampleApp || mapSampleAppBetween)
        {
            builder.Services.AddBlueprintApi<SampleBlueprintApp, SampleBlueprintAppExecutor>(
                static blueprint => blueprint.AddResourceAuthorizationProvider<ScopePairClaimAuthorizationProvider>());

            // The sample app has an [IdempotencyKey] operation, so the host refuses to start without a store. These tests
            // never call it, so a store that refuses to be used is enough.
            builder.Services.AddScoped<Blueprint.Persistence.IIdempotencyStore, UnusedIdempotencyStore>();
        }

        var app = builder.Build();

        // Records each request whose HTTP context IHttpContextAccessor no longer gives once the rest of the pipeline has
        // run, as middleware wrapping an MCP endpoint would see it.
        var ambient = app.Services.GetRequiredService<AmbientContextProbe>();
        var accessor = app.Services.GetRequiredService<IHttpContextAccessor>();

        app.Use(async (context, next) =>
        {
            ambient.Started();

            try
            {
                await next(context);
            }
            finally
            {
                ambient.Finished(context.Request.Path.Value, ReferenceEquals(accessor.HttpContext, context));
            }
        });

        // Gives a request the client certificate its X-Client-Certificate header names, as a connection over TLS that
        // presented one carries it, without the tests needing TLS.
        app.Use((context, next) =>
        {
            if (context.Request.Headers[ClientCertificateHeader] is [{ } subject])
            {
                context.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature { ClientCertificate = CreateCertificate(subject) });
            }

            return next(context);
        });

        // A host may authenticate before it routes, so its route constraints and matcher policies read the user.
        if (authenticateBeforeRouting)
        {
            app.UseAuthentication();
            app.UseRouting();
        }
        else
        {
            app.UseRouting();
            app.UseAuthentication();
        }

        if (tenantMiddleware)
        {
            app.Use(SetCurrentTenantAsync);
        }

        app.UseAuthorization();
        app.UseRateLimiter();

        app.MapBlueprintApi<McpTestBlueprintApp, McpTestBlueprintAppExecutor>("api/")
            .Add(endpoint =>
            {
                if (endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(PolicyGuardedMcpQuery)))
                {
                    endpoint.Metadata.Add(new AuthorizeAttribute(AdminPolicy));
                }

                if (endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(RequirementGuardedMcpQuery)))
                {
                    endpoint.Metadata.Add(new BlueRoleAuthorizeAttribute());
                }

                if (endpointResourceUpperCase
                    && endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(App.Upper.GetFooMcpQuery)))
                {
                    endpoint.Metadata.Add(new AuthorizationPolicyBuilder().AddRequirements(new EndpointResourceRequirement()).Build());
                }

                if (hostRestrictUpperCase
                    && endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(App.Upper.GetFooMcpQuery)))
                {
                    endpoint.Metadata.Add(new HostAttribute("admin.example.test"));
                }

                if (rateLimitLowerCase
                    && endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(App.Lower.GetfooMcpQuery)))
                {
                    endpoint.Metadata.Add(new EnableRateLimitingAttribute("api"));
                }

                if (globalLimiterPerPath
                    && endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(ClientCertificateMcpQuery)))
                {
                    endpoint.Metadata.Add(new DisableRateLimitingAttribute());
                }

                if (endpoint.Metadata.OfType<ApiOperationDescriptor>().Any(static d => d.OperationType == typeof(WhoAmIMcpQuery)))
                {
                    endpoint.Metadata.Add(new AuthorizeAttribute { AuthenticationSchemes = AuthorizationRolesScheme });
                    endpoint.Metadata.Add(new AllowAnonymousAttribute());
                }
            });

        if (mapSampleAppBetween)
        {
            app.MapBlueprintApi<SampleBlueprintApp, SampleBlueprintAppExecutor>("sample/");
        }

        var tools = tenantMiddleware
            ? app.MapBlueprintMcp<McpTestBlueprintApp>("api/mcp", static operation => operation.Use(SetCurrentTenantAsync))
            : app.MapBlueprintMcp<McpTestBlueprintApp>("api/mcp");

        if (globalLimiterPerPath)
        {
            tools.DisableRateLimiting();
        }

        if (adminFallback)
        {
            tools.RequireAuthorization(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        }

        if (mcpOnlyScheme)
        {
            tools.RequireAuthorization(new AuthorizationPolicyBuilder(McpOnlyScheme).RequireAuthenticatedUser().Build());
        }

        if (mapAdminCopy)
        {
            app.MapBlueprintApi<McpTestBlueprintApp, McpTestBlueprintAppExecutor>("admin/").RequireAuthorization(AdminPolicy);
            app.MapBlueprintMcp<McpTestBlueprintApp>("admin/mcp");
        }

        if (mapGrouped)
        {
            var group = app.MapGroup("grouped").RequireAuthorization(AdminPolicy);

            group.MapBlueprintApi<McpTestBlueprintApp, McpTestBlueprintAppExecutor>("api/");
            group.MapBlueprintMcp<McpTestBlueprintApp>("api/mcp").AllowAnonymous();
        }

        if (mapTenantGroup)
        {
            var tenant = app.MapGroup("tenants/{TenantId}");

            tenant.MapBlueprintApi<McpTestBlueprintApp, McpTestBlueprintAppExecutor>("api/");
            tenant.MapBlueprintMcp<McpTestBlueprintApp>("api/mcp");
        }

        if (mapSampleApp)
        {
            app.MapBlueprintApi<SampleBlueprintApp, SampleBlueprintAppExecutor>("sample/");
            app.MapBlueprintMcp<SampleBlueprintApp>("sample/mcp");
        }

        await app.StartAsync();

        return new McpTestHost(app, new Uri(app.Urls.First().TrimEnd('/') + "/"));
    }

    /// <summary>Sets the request's <see cref="CurrentTenant"/> to the signed-in caller's roles, as tenant middleware would.</summary>
    private static Task SetCurrentTenantAsync(HttpContext context, RequestDelegate next)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            context.RequestServices.GetRequiredService<CurrentTenant>().Id =
                string.Join(',', context.User.FindAll(System.Security.Claims.ClaimTypes.Role).Select(static c => c.Value));
        }

        return next(context);
    }

    /// <summary>Makes an HTTP client addressed at the host, signed in with <paramref name="roles"/>.</summary>
    /// <param name="roles">The caller's roles, comma-separated, or <see langword="null"/> for an anonymous caller.</param>
    /// <returns>The client.</returns>
    public System.Net.Http.HttpClient CreateHttpClient(string? roles = null)
    {
        var client = new System.Net.Http.HttpClient { BaseAddress = this.BaseAddress };

        if (roles is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Roles " + roles);
        }

        return client;
    }

    /// <summary>Connects an MCP client to the tools at <paramref name="path"/>, signed in with <paramref name="roles"/>.</summary>
    /// <param name="path">The MCP endpoint's path.</param>
    /// <param name="roles">The caller's roles, comma-separated, or <see langword="null"/> for an anonymous caller.</param>
    /// <param name="authorization">
    /// The <c>Authorization</c> header the client sends in place of the one <paramref name="roles"/> makes, or
    /// <see langword="null"/>.
    /// </param>
    /// <param name="mcpOnlyRoles">The roles the client's <see cref="McpOnlyRolesHeader"/> names, or <see langword="null"/>.</param>
    /// <param name="clientCertificate">
    /// The subject of the client certificate the host gives the client's connection (<see cref="ClientCertificateHeader"/>),
    /// or <see langword="null"/> for none.
    /// </param>
    /// <returns>The connected client.</returns>
    public async Task<McpClient> ConnectAsync(
        string path = "api/mcp",
        string? roles = null,
        string? authorization = null,
        string? mcpOnlyRoles = null,
        string? clientCertificate = null)
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri(this.BaseAddress, path),
            TransportMode = HttpTransportMode.StreamableHttp,
        };

        var headers = new Dictionary<string, string>();

        if ((authorization ?? (roles is null ? null : "Roles " + roles)) is { } header)
        {
            headers["Authorization"] = header;
        }

        if (mcpOnlyRoles is not null)
        {
            headers[McpOnlyRolesHeader] = mcpOnlyRoles;
        }

        if (clientCertificate is not null)
        {
            headers[ClientCertificateHeader] = clientCertificate;
        }

        options.AdditionalHeaders = headers;

        return await McpClient.CreateAsync(new HttpClientTransport(options));
    }

    /// <summary>
    /// Reads every operation id of the OpenAPI document served at <paramref name="basePath"/>, by its method and path.
    /// </summary>
    /// <param name="basePath">The API's base path, such as <c>api/</c>.</param>
    /// <returns>The ids, keyed by lower-case method and path relative to the base path.</returns>
    public async Task<Dictionary<(string Method, string Path), string>> GetOperationIdsAsync(string basePath = "api/")
    {
        using var http = this.CreateHttpClient("Admin");
        using var document = JsonDocument.Parse(await http.GetStringAsync(basePath + ".blueprint/openapi.json"));

        return document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(static path => path.Value.EnumerateObject()
                .Where(static method => method.Value.ValueKind == JsonValueKind.Object && method.Value.TryGetProperty("operationId", out _))
                .Select(method => (Key: (method.Name, path.Name), Id: method.Value.GetProperty("operationId").GetString()!)))
            .ToDictionary(static e => e.Key, static e => e.Id);
    }

    private static X509Certificate2 CreateCertificate(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await this._app.StopAsync();
        await this._app.DisposeAsync();
    }

    /// <summary>
    /// Records the requests whose HTTP context <see cref="IHttpContextAccessor"/> no longer gave once the rest of the
    /// pipeline had run.
    /// </summary>
    public sealed class AmbientContextProbe
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string?> _lost = new();
        private int _inFlight;

        /// <summary>Gets the paths of the requests whose context was lost.</summary>
        public IReadOnlyCollection<string?> Lost => this._lost;

        /// <summary>Waits until no request is in flight.</summary>
        /// <returns>A task that completes when none is, or after five seconds.</returns>
        public async Task WaitForIdleAsync()
        {
            for (var i = 0; i < 100 && Volatile.Read(ref this._inFlight) > 0; i++)
            {
                await Task.Delay(50);
            }
        }

        /// <summary>Records that a request has started.</summary>
        internal void Started()
        {
            Interlocked.Increment(ref this._inFlight);
        }

        /// <summary>Records that a request has finished, and whether the accessor still gave its context.</summary>
        /// <param name="path">The request's path.</param>
        /// <param name="hasContext">Whether the accessor gave the request's context.</param>
        internal void Finished(string? path, bool hasContext)
        {
            if (!hasContext)
            {
                this._lost.Enqueue(path);
            }

            Interlocked.Decrement(ref this._inFlight);
        }
    }

    /// <summary>
    /// An <see cref="AuthorizeAttribute"/> that, beyond an authenticated caller, requires the <c>Blue</c> role through
    /// <see cref="IAuthorizationRequirementData"/> rather than a named policy.
    /// </summary>
    private sealed class BlueRoleAuthorizeAttribute : AuthorizeAttribute, IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements()
        {
            return [new RolesAuthorizationRequirement(["Blue"])];
        }
    }

    /// <summary>A requirement only <see cref="EndpointResourceHandler"/> meets, when it is given an endpoint.</summary>
    public sealed class EndpointResourceRequirement : IAuthorizationRequirement
    {
    }

    /// <summary>Meets <see cref="EndpointResourceRequirement"/> when the resource authorised is an endpoint.</summary>
    private sealed class EndpointResourceHandler : AuthorizationHandler<EndpointResourceRequirement, Endpoint>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, EndpointResourceRequirement requirement, Endpoint resource)
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }

    private sealed class HeaderRolesOptions : AuthenticationSchemeOptions
    {
        public string Header { get; set; } = "Authorization";

        public string Prefix { get; set; } = string.Empty;
    }

    /// <summary>Signs a caller in with the roles a header names, after the scheme's prefix.</summary>
    private sealed class HeaderRolesAuthenticationHandler(
        IOptionsMonitor<HeaderRolesOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<HeaderRolesOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = this.Request.Headers[this.Options.Header].ToString();

            if (header.Length == 0 || !header.StartsWith(this.Options.Prefix, StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = header[this.Options.Prefix.Length..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static role => new Claim(System.Security.Claims.ClaimTypes.Role, role))
                .Append(new Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "tester"));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, this.Scheme.Name));

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, this.Scheme.Name)));
        }
    }

    private sealed class UnusedIdempotencyStore : Blueprint.Persistence.IIdempotencyStore
    {
        public ValueTask<Blueprint.Persistence.IdempotencyRecord?> FindAsync(string scope, string caller, string key, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("This MCP test host registers no idempotency store.");
        }

        public void Add(Blueprint.Persistence.IdempotencyRecord record)
        {
            throw new NotSupportedException("This MCP test host registers no idempotency store.");
        }
    }
}
