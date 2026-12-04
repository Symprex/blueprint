using System.Net;
using System.Net.Http.Headers;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Sample.Gateway.Api;
using FluentAssertions;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// Issue #251: a client registered with <c>ForwardIdempotencyKey()</c> sends the idempotency key of the request being
/// served on a call that is not handed its context, such as a typed client's, derived per call as a forward's is
/// (ADR 0003, App-wide keys).
/// </summary>
public sealed class ForwardIdempotencyKeyHandlerTests : IAsyncLifetime
{
    private static readonly Uri _baseAddress = new("https://upstream.example.test/api/");

    private readonly GatewayContextFactory _contexts = new();
    private readonly List<HttpRequestMessage> _sent = [];

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this._contexts.DisposeAsync();
    }

    [Fact]
    public async Task A_typed_client_call_sends_the_callers_key_derived()
    {
        await using var provider = this.BuildProvider(optIn: true);
        this.Serve(provider, this.Request("key-1"));

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        var key = this._sent.Should().ContainSingle().Which.Headers.GetValues("Idempotency-Key").Should().ContainSingle().Subject;
        key.Should().MatchRegex("^[0-9a-f]{64}$", "the key is derived, never the caller's own");
    }

    [Fact]
    public async Task Calls_to_two_operations_send_different_keys()
    {
        await using var provider = this.BuildProvider(optIn: true);
        this.Serve(provider, this.Request("key-1"));
        var api = provider.GetRequiredService<ISampleContractApi>();

        await api.GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });
        await api.GetTemplateHistoryAsync(new GetTemplateHistoryQuery { Id = "t-1" });

        this.SentKeys().Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Two_calls_to_one_operation_send_different_keys_and_a_retry_sends_them_again()
    {
        await using var provider = this.BuildProvider(optIn: true);
        var api = provider.GetRequiredService<ISampleContractApi>();

        this.Serve(provider, this.Request("key-1"));
        await api.GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });
        await api.GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });
        var first = this.SentKeys();

        this._sent.Clear();
        this.Serve(provider, this.Request("key-1"));
        await api.GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });
        await api.GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        first.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        this.SentKeys().Should().Equal(first, "a retry of the request served makes the same calls in the same order");
    }

    [Fact]
    public async Task A_key_the_call_set_is_kept()
    {
        await using var provider = this.BuildProvider(optIn: true);
        this.Serve(provider, this.Request("key-1"));

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(
            new GetTemplateQuery { Id = "t-1" },
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Idempotency-Key", "from-options") });

        this.SentKeys().Should().Equal("from-options");
    }

    [Fact]
    public async Task A_request_with_no_key_sends_none()
    {
        await using var provider = this.BuildProvider(optIn: true);
        this.Serve(provider, this.Request(key: null));

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_with_no_identity_sends_none()
    {
        await using var provider = this.BuildProvider(optIn: true);
        var context = this.Request("key-1");
        context.UserPrincipal = null;
        this.Serve(provider, context);

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_call_made_outside_an_incoming_request_sends_none()
    {
        // Background work and message handlers run with no HTTP request, so they have no key to send on.
        await using var provider = this.BuildProvider(optIn: true);
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = null;

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_call_during_a_request_that_is_not_a_blueprint_operation_sends_none()
    {
        await using var provider = this.BuildProvider(optIn: true);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["Idempotency-Key"] = "key-1";
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = httpContext;

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_forward_from_a_nested_context_sends_no_key_through_an_opted_in_client()
    {
        // A forward that passes its context decides its key itself, and a nested execution ignores the root's key. The
        // handler used to find the root's context and give the nested forward a key derived from the root's.
        await using var provider = this.BuildProvider(optIn: true);
        var root = this.Request("key-1");
        this.Serve(provider, root);

        await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(
                root.CreateNested(new AddGatewayTenantNoteCommand()),
                new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_forward_from_the_root_context_through_an_opted_in_client_sends_the_forwards_key_once()
    {
        await using var provider = this.BuildProvider(optIn: true);
        var root = this.Request("key-1");
        this.Serve(provider, root);

        await BlueprintClientTransport.Create<SampleContractApi>(provider)
            .ForwardAsync<GetTemplateQuery, Results<OkResult<TemplateApiResource>, NotFoundResult<TemplateApiResource>>>(
                root,
                new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.GetValues("Idempotency-Key").Should().ContainSingle()
            .Which.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task A_client_registered_without_it_sends_nothing_new()
    {
        await using var provider = this.BuildProvider(optIn: false);
        this.Serve(provider, this.Request("key-1"));

        await provider.GetRequiredService<ISampleContractApi>().GetTemplateAsync(new GetTemplateQuery { Id = "t-1" });

        this._sent.Should().ContainSingle().Which.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task Opting_in_has_the_host_expose_the_operation_context()
    {
        await using var optedIn = this.BuildProvider(optIn: true);
        await using var notOptedIn = this.BuildProvider(optIn: false);

        optedIn.GetRequiredService<Microsoft.Extensions.Options.IOptions<Blueprint.Runtime.Http.BlueprintHttpOptions>>().Value
            .ExposeOperationContext.Should().BeTrue();
        notOptedIn.GetService<Microsoft.Extensions.Options.IOptions<Blueprint.Runtime.Http.BlueprintHttpOptions>>()?.Value
            .ExposeOperationContext.Should().NotBe(true);
    }

    // The gateway's operation being served, with an authenticated caller and, when given, the key its request sent.
    private ApiOperationContext Request(string? key)
    {
        var context = this._contexts.For<AddGatewayTenantNoteCommand>();
        context.UserPrincipal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "caller-1")],
            authenticationType: "Bearer"));

        if (key is not null)
        {
            context.HttpContext!.Request.Headers["Idempotency-Key"] = key;
        }

        return context;
    }

    // Serves the context's request, as the host does with ExposeOperationContext on.
    private void Serve(ServiceProvider provider, ApiOperationContext context)
    {
        context.HttpContext!.Features.Set(context);
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context.HttpContext;
    }

    private List<string> SentKeys()
    {
        return this._sent.Select(static request => request.Headers.GetValues("Idempotency-Key").Single()).ToList();
    }

    private ServiceProvider BuildProvider(bool optIn)
    {
        var services = new ServiceCollection();
        services.AddHttpContextAccessor();
        var builder = services.AddBlueprintClient<ISampleContractApi, SampleContractApi>((_, client) => client.BaseAddress = _baseAddress)
            .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpHandler(request =>
            {
                this._sent.Add(request);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        request.RequestUri!.AbsolutePath.EndsWith("/history", StringComparison.Ordinal) ? "[]" : """{"id":"t","name":"n"}""",
                        new MediaTypeHeaderValue("application/json")),
                };
            }));

        if (optIn)
        {
            builder.ForwardIdempotencyKey();
        }

        return services.BuildServiceProvider();
    }
}
