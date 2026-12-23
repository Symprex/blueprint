using System.Net;
using System.Text;
using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Idempotency;
using Blueprint.Persistence;
using Blueprint.Retry;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.SourceGenerator.Sample.Gateway.Api;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// Issue #242: a forward that passes its context sends the idempotency key its caller sent on as the upstream request's
/// <c>Idempotency-Key</c>, with no key property on either operation to copy it through, so a gateway does not drop the key
/// an inner app's app-wide idempotency (<c>UseIdempotencyKeys()</c>) reads (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, App-wide keys).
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
    public async Task The_callers_key_is_sent_on_derived_the_same_whether_it_came_quoted_bare_or_on_the_context()
    {
        var quoted = await this.ForwardKeysAsync(this.WithHeader("\"key-1\""), "first");
        var bare = await this.ForwardKeysAsync(this.WithHeader("key-1"), "first");
        var onContext = await this.ForwardKeysAsync(this.WithContextKey("key-1"), "first");

        quoted.Should().ContainSingle().Which.Should().NotBe("key-1").And.NotBe("\"key-1\"");
        bare.Should().Equal(quoted);
        onContext.Should().Equal(quoted);
    }

    [Fact]
    public async Task A_key_an_in_process_caller_set_on_the_context_is_sent_on_over_the_header()
    {
        var context = this.WithHeader("from-header");
        context.IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("from-context");

        var sent = await this.ForwardKeysAsync(context, "first");

        sent.Should().Equal(await this.ForwardKeysAsync(this.WithContextKey("from-context"), "first"))
            .And.NotEqual(await this.ForwardKeysAsync(this.WithHeader("from-header"), "first"));
    }

    [Fact]
    public async Task A_caller_with_no_key_sends_none()
    {
        var sent = await this.ForwardNoteAsync(static _ => { });

        sent.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task Each_forward_to_the_same_inner_operation_sends_a_key_of_its_own_and_a_retry_sends_the_same_keys()
    {
        // Both forwards used to send the caller's key, so the inner app took the second for a repeat of the first: replayed
        // when the two were alike, refused with a 422 when not.
        var first = await this.ForwardKeysAsync(this.WithHeader("key-1"), "first", "second");
        var retry = await this.ForwardKeysAsync(this.WithHeader("key-1"), "first", "second");

        first.Should().OnlyHaveUniqueItems().And.HaveCount(2);
        retry.Should().Equal(first);
    }

    [Fact]
    public async Task A_forwards_key_does_not_collide_with_one_a_caller_could_send()
    {
        // The second forward under key-1 used to send key-1:2, which a request sent with the key key-1:2 also sent first.
        var underKey = await this.ForwardKeysAsync(this.WithHeader("key-1"), "first", "second");
        var underSuffixedKey = await this.ForwardKeysAsync(this.WithHeader("key-1:2"), "first");

        underKey.Should().NotContain(underSuffixedKey);
    }

    [Fact]
    public async Task Forwards_two_hops_deep_do_not_collide_across_branches()
    {
        // A gateway forwarding to a gateway: its first forward's second forward, and its second forward's first, used to
        // send the same key.
        var hopOne = await this.ForwardKeysAsync(this.WithHeader("key-1"), "first", "second");
        var firstThenSecond = (await this.ForwardKeysAsync(this.WithHeader(hopOne[0]), "first", "second"))[1];
        var secondThenFirst = (await this.ForwardKeysAsync(this.WithHeader(hopOne[1]), "first"))[0];

        firstThenSecond.Should().NotBe(secondThenFirst);
    }

    [Fact]
    public async Task First_forwards_to_different_operations_send_different_keys()
    {
        // The derived key used to leave out the operation, so first forwards to two gateway operations sent one key, and if
        // both forwarded on to the same command, the second was replayed or refused with a 422.
        var sent = new List<string>();
        var client = CreateClient(request =>
        {
            sent.Add(request.Headers.GetValues("Idempotency-Key").Single());

            return Json(request.RequestUri!.AbsolutePath.Contains("note", StringComparison.OrdinalIgnoreCase) ? NoteJson : """{"jobId":"job-1"}""");
        });
        var context = this.WithHeader("key-1");

        await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(context, new AddTenantNoteCommand { TenantId = "tenant-1", Text = "first" });
        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(context, new StartTemplateExportCommand { NameFilter = "x" });

        sent.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("\"   \"")]
    [InlineData("over")]
    [InlineData("key\t1")]
    [InlineData("kéy")]
    public async Task An_invalid_key_is_sent_on_as_it_came_for_the_inner_app_to_refuse(string key)
    {
        // A whitespace-only, overlong, tabbed or non-ASCII key used to become a valid derived one, so the inner app ran the
        // command rather than refusing it with a 400.
        key = key == "over" ? new string('k', 256) : key;

        var sent = await this.ForwardKeysAsync(this.WithHeader(key), "first");

        sent.Should().Equal(key);
    }

    [Fact]
    public async Task Two_callers_sending_the_same_key_forward_different_keys()
    {
        // A forward may authenticate as the gateway rather than the caller, so the inner app scopes every caller's key to
        // one identity. The derived key used to leave out the caller, so two callers who picked the same key sent one, and
        // the second was replayed the first's answer or refused with a 422.
        var alice = this.WithHeader("key-1");
        alice.UserAuthorisationContext = new Caller("alice");
        var bob = this.WithHeader("key-1");
        bob.UserAuthorisationContext = new Caller("bob");

        var fromAlice = await this.ForwardKeysAsync(alice, "first");
        var fromBob = await this.ForwardKeysAsync(bob, "first");
        var fromAliceAgain = await this.ForwardKeysAsync(WithCaller(this.WithHeader("key-1"), "alice"), "first");

        fromAlice.Should().NotEqual(fromBob);
        fromAliceAgain.Should().Equal(fromAlice, "a retry by the same caller sends the same key");
    }

    [Fact]
    public async Task Different_gateway_operations_sending_the_same_key_forward_different_keys()
    {
        // A key is scoped to the operation it was sent to, so a caller may send one key to two gateway operations. The
        // derived key used to leave out the operation forwarding, so both forwarded one key on to the same command, and the
        // second was replayed or refused with a 422.
        var fromNotes = this.ContextFor<AddGatewayTenantNoteCommand>();
        fromNotes.IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1");
        var fromExports = this.ContextFor<StartGatewayTemplateExportCommand>();
        fromExports.IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1");

        var sent = await this.ForwardKeysAsync(fromNotes, "first");
        sent.AddRange(await this.ForwardKeysAsync(fromExports, "first"));

        sent.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_forward_from_the_context_a_provider_is_given_keeps_its_key_whichever_context_forwards_first()
    {
        // The context CanExecuteAsync gives a provider shares the asking one's request and its data, where forwards are
        // counted. Were the count to leave out the operation forwarding, the two contexts would number each other's
        // forwards, so a retry that ran them in the other order would send both new keys, and the inner app run both again.
        async Task<(string? Handler, string? Provider)> ForwardAsync(bool handlerFirst)
        {
            string? fromProvider = null;
            await using var services = JudgedBy(async judged => fromProvider = await ForwardKeyAsync(judged));
            var context = this.WithHeader("shared");
            context.ServiceProvider = services;

            var fromHandler = handlerFirst ? await ForwardKeyAsync(context) : null;
            (await context.CanExecuteAsync<GetServiceTemplateQuery>(new ResourceKey("/templates/t-1"))).IsAllowed.Should().BeTrue();

            return (fromHandler ?? await ForwardKeyAsync(context), fromProvider);
        }

        var first = await ForwardAsync(handlerFirst: true);
        var retry = await ForwardAsync(handlerFirst: false);

        first.Handler.Should().MatchRegex("^[0-9a-f]{64}$");
        first.Provider.Should().MatchRegex("^[0-9a-f]{64}$", "the provider's context serves the same request, which sent the key").And.NotBe(first.Handler);
        retry.Should().Be(first);
    }

    [Fact]
    public async Task Two_authenticated_callers_the_gateway_has_no_user_context_for_forward_different_keys()
    {
        // A gateway may authenticate its callers without resolving a user context. The caller used to be left out then, so
        // two callers who picked the same key, forwarded under the gateway's own credential, sent one key.
        var alice = WithPrincipal(this.WithHeader("key-1"), "alice");
        var bob = WithPrincipal(this.WithHeader("key-1"), "bob");

        var fromAlice = await this.ForwardKeysAsync(alice, "first");
        var fromBob = await this.ForwardKeysAsync(bob, "first");
        var fromAliceAgain = await this.ForwardKeysAsync(WithPrincipal(this.WithHeader("key-1"), "alice"), "first");

        fromAlice.Should().NotEqual(fromBob);
        fromAliceAgain.Should().Equal(fromAlice, "a retry by the same caller sends the same key");
    }

    [Fact]
    public async Task Two_authenticated_in_process_callers_with_no_user_context_forward_different_keys()
    {
        // An in-process execution has a principal but no HTTP context. Only the HTTP context's user used to be read, so two
        // such callers who picked the same key sent one key.
        var fromAlice = await this.ForwardKeysAsync(this.InProcess("key-1", "alice"), "first");
        var fromBob = await this.ForwardKeysAsync(this.InProcess("key-1", "bob"), "first");
        var fromAliceAgain = await this.ForwardKeysAsync(this.InProcess("key-1", "alice"), "first");

        fromAlice.Should().NotEqual(fromBob);
        fromAliceAgain.Should().Equal(fromAlice, "a retry by the same caller sends the same key");
    }

    [Fact]
    public async Task A_caller_with_no_identity_sends_no_key()
    {
        // Callers with no identity are told apart by nothing but their keys, so two who picked the same key would be given
        // one another's responses; a key is never forwarded for them, as a declared key refuses a request with no caller id.
        var sent = await this.ForwardNoteAsync(static context =>
        {
            context.UserPrincipal = null;
            context.HttpContext!.Request.Headers["Idempotency-Key"] = "key-1";
        });

        sent.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task The_inner_operations_own_key_property_is_not_sent_for_a_caller_with_no_identity()
    {
        // An exposed or Forwarded key is the caller's, copied into the inner operation's key property.
        HttpRequestMessage? sent = null;
        var client = CreateClient(request =>
        {
            sent = request;

            return Json("""{"jobId":"job-1"}""");
        });
        var context = this.ContextFor<StartGatewayTemplateExportCommand>();
        context.UserPrincipal = null;

        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(
            context,
            new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("from-caller"), NameFilter = "x" });

        sent!.Headers.Contains("Idempotency-Key").Should().BeFalse();
    }

    [Fact]
    public async Task A_key_ModifyRequest_set_is_sent_for_a_caller_with_no_identity()
    {
        var sent = await this.ForwardNoteAsync(
            static context => context.UserPrincipal = null,
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Idempotency-Key", "from-options") });

        sent.Headers.GetValues("Idempotency-Key").Should().Equal("from-options");
    }

    [Fact]
    public async Task Callers_one_subject_names_at_two_issuers_forward_different_keys()
    {
        // A host may trust more than one issuer, and each names its own subjects. Only the subject used to be read, so a
        // subject one issuer named and the same subject another named forwarded one key.
        var fromFirst = await this.ForwardKeysAsync(this.FromIssuer("issuer-a"), "first");
        var fromSecond = await this.ForwardKeysAsync(this.FromIssuer("issuer-b"), "first");
        var fromFirstAgain = await this.ForwardKeysAsync(this.FromIssuer("issuer-a"), "first");

        fromFirst.Should().NotEqual(fromSecond);
        fromFirstAgain.Should().Equal(fromFirst, "a retry by the same caller sends the same key");
    }

    [Fact]
    public async Task A_forwarded_key_is_never_over_255_characters()
    {
        var sent = await this.ForwardKeysAsync(this.WithHeader(new string('k', 255)), "first", "second");

        sent.Should().OnlyHaveUniqueItems().And.AllSatisfy(static key => key.Length.Should().BeInRange(1, 255));
    }

    [Fact]
    public async Task Forwards_one_context_makes_in_parallel_each_send_a_key_of_their_own()
    {
        // The forwards are counted in the context's data, which is not safe across threads: uncounted under a lock, parallel
        // forwards could lose a count, sending one key twice, or break the dictionary.
        var sent = new System.Collections.Concurrent.ConcurrentBag<string>();
        var client = CreateClient(request =>
        {
            sent.Add(request.Headers.GetValues("Idempotency-Key").Single());

            return Json(NoteJson);
        });
        var context = this.WithContextKey("shared");

        // A test DefaultHttpContext creates its request headers on first read, which is not safe across threads; a host's
        // server has them in place before the request runs.
        _ = context.HttpContext!.Request.Headers;

        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(
            context,
            new AddTenantNoteCommand { TenantId = "tenant-1", Text = "hello" }))));

        sent.Should().HaveCount(64).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_rerun_sends_the_key_the_failed_attempt_sent()
    {
        // The forwards are counted in the context's data. Were a failed attempt's count kept, the rerun's first forward would
        // be numbered the second and sent under a new key, and the inner app would run again what it did for that attempt.
        var sent = new List<string>();
        var client = CreateClient(request =>
        {
            sent.Add(request.Headers.GetValues("Idempotency-Key").Single());

            return Json(NoteJson);
        });
        var context = this.WithHeader("key-1");
        var policies = PipelineHelpers.ResolveRetryPolicies(
            context.ServiceProvider,
            nameof(AddGatewayTenantNoteCommand),
            [new RetryPolicyUse(RetryOnAttribute.DbConcurrencyConflict, 1)]);

        var result = await PipelineHelpers.ExecuteRetryingAsync(
            sent,
            context,
            policies,
            async (_, attempt) =>
            {
                await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(attempt, new AddTenantNoteCommand { TenantId = "tenant-1", Text = "hello" });

                return sent.Count > 1
                    ? NoResultOperationResult.Instance
                    : throw new ApiException("Refused", new ConcurrencyConflictException("refused", new InvalidOperationException("the store's own")), 409);
            },
            NullLogger.Instance);

        result.Should().BeSameAs(NoResultOperationResult.Instance);
        sent.Should().HaveCount(2);
        sent[1].Should().Be(sent[0]);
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
    public async Task The_inner_operations_own_key_property_is_sent_once_over_the_callers_and_derived()
    {
        // #253: the key property's value used to be sent raw. Behind an upstream credential that authenticates every caller
        // as one service identity, two callers who chose one key then shared the inner app's record.
        var sent = await this.ForwardExportAsync(
            static context => context.HttpContext!.Request.Headers["Idempotency-Key"] = "from-caller",
            "own-key");

        sent.Headers.GetValues("Idempotency-Key").Should().ContainSingle()
            .Which.Should().NotBe("own-key").And.MatchRegex("^[0-9a-f]{64}$")
            .And.Be((await this.ForwardExportAsync(static _ => { }, "own-key")).Headers.GetValues("Idempotency-Key").Single(), "the caller's own key does not change the property's");
    }

    [Fact]
    public async Task Two_callers_who_put_one_key_in_the_inner_operations_key_property_send_different_keys()
    {
        var fromAlice = await this.ForwardExportAsync(context => WithPrincipal(context, "alice"), "key-1");
        var fromBob = await this.ForwardExportAsync(context => WithPrincipal(context, "bob"), "key-1");
        var fromAliceAgain = await this.ForwardExportAsync(context => WithPrincipal(context, "alice"), "key-1");

        fromAlice.Headers.GetValues("Idempotency-Key").Should().NotEqual(fromBob.Headers.GetValues("Idempotency-Key"));
        fromAliceAgain.Headers.GetValues("Idempotency-Key").Should().Equal(fromAlice.Headers.GetValues("Idempotency-Key"), "a retry by the same caller sends the same key");
    }

    [Fact]
    public async Task A_key_the_inner_operations_key_property_carries_is_derived_as_the_callers_own_key_would_be()
    {
        // An [Expose] gateway copies the caller's key into the property, so whether it travels there or on the context, the
        // inner app is sent one key for it.
        var fromProperty = await this.ForwardExportAsync(static _ => { }, "key-1");
        var fromCaller = await this.ForwardExportAsync(static context => context.HttpContext!.Request.Headers["Idempotency-Key"] = "key-1", key: null);

        fromProperty.Headers.GetValues("Idempotency-Key").Should().Equal(fromCaller.Headers.GetValues("Idempotency-Key"));
    }

    [Fact]
    public async Task A_key_ModifyRequest_set_is_kept_over_the_inner_operations_key_property()
    {
        var sent = await this.ForwardExportAsync(
            static _ => { },
            "own-key",
            new CallOptions { ModifyRequest = static request => request.Headers.Add("Idempotency-Key", "from-options") });

        sent.Headers.GetValues("Idempotency-Key").Should().Equal("from-options");
    }

    [Fact]
    public async Task A_forward_that_does_not_pass_its_context_sends_the_key_property_as_it_is()
    {
        // With no context there is no caller to derive from: the call chose the key itself.
        HttpRequestMessage? sent = null;
        var client = CreateClient(request =>
        {
            sent = request;

            return Json("""{"jobId":"job-1"}""");
        });

        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(new StartTemplateExportCommand { IdempotencyKey = IdempotencyKey.Parse("own-key"), NameFilter = "x" });

        sent!.Headers.GetValues("Idempotency-Key").Should().Equal("own-key");
    }

    [Fact]
    public async Task Providers_asked_in_parallel_of_a_context_with_no_data_yet_each_forward_a_key_of_their_own()
    {
        // A context's data is created on first use, and the context CanExecuteAsync gives each provider shares it. Were it
        // created without synchronisation, checks made at the same moment could each be handed a dictionary of their own,
        // count their forwards apart, and send one key twice.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var sent = new System.Collections.Concurrent.ConcurrentBag<string?>();
            await using var services = JudgedBy(async judged => sent.Add(await ForwardKeyAsync(judged)));
            var context = this.WithHeader("shared");
            context.ServiceProvider = services;
            context.HasData.Should().BeFalse("the race is in creating the context's data");

            using var start = new Barrier(16);
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                start.SignalAndWait();
                await context.CanExecuteAsync<GetServiceTemplateQuery>(new ResourceKey("/templates/t-1"));
            })));

            sent.Should().HaveCount(16).And.NotContainNulls().And.OnlyHaveUniqueItems();
        }
    }

    [Fact]
    public async Task Overlapping_forwards_keep_their_keys_when_their_credentials_complete_in_another_order_on_a_retry()
    {
        // The forward's ordinal used to be taken after its credential was applied, so two overlapping forwards whose
        // credentials completed in another order on the retry swapped keys, and each was refused as a reused key.
        var first = await ForwardTwoAsync(this.WithHeader("key-1"), completeSecondFirst: false);
        var retry = await ForwardTwoAsync(this.WithHeader("key-1"), completeSecondFirst: true);

        first.Values.Should().OnlyHaveUniqueItems();
        retry.Should().Equal(first);

        // Two forwards from one context, started in order, each authenticated with an upstream credential that completes
        // when the test says, as a token exchange does. Each request is told apart by the note's text.
        static async Task<Dictionary<string, string>> ForwardTwoAsync(Blueprint.Runtime.Exec.ApiOperationContext context, bool completeSecondFirst)
        {
            var sent = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            var client = CreateClient(request =>
            {
                var text = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())
                    .RootElement.GetProperty("text").GetString()!;
                sent[text] = request.Headers.GetValues("Idempotency-Key").Single();

                return Json(NoteJson);
            });

            var firstGate = new GatedCredential();
            var secondGate = new GatedCredential();

            var firstSent = client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(
                context, new AddTenantNoteCommand { TenantId = "tenant-1", Text = "first" }, firstGate, options: null, CancellationToken.None);
            var secondSent = client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(
                context, new AddTenantNoteCommand { TenantId = "tenant-1", Text = "second" }, secondGate, options: null, CancellationToken.None);

            (completeSecondFirst ? secondGate : firstGate).Complete();
            await (completeSecondFirst ? secondSent : firstSent);
            (completeSecondFirst ? firstGate : secondGate).Complete();
            await Task.WhenAll(firstSent, secondSent);

            return new Dictionary<string, string>(sent);
        }
    }

    private sealed class GatedCredential : IUpstreamCredential
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete()
        {
            this._gate.SetResult();
        }

        public async ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await this._gate.Task;
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "exchanged");
        }
    }

    private async Task<HttpRequestMessage> ForwardExportAsync(Action<Blueprint.Runtime.Exec.ApiOperationContext> configure, string? key, CallOptions? options = null)
    {
        HttpRequestMessage? sent = null;
        var client = CreateClient(request =>
        {
            sent = request;

            return Json("""{"jobId":"job-1"}""");
        });
        var context = this.ContextFor<StartGatewayTemplateExportCommand>();
        configure(context);

        await client.ForwardAsync<StartTemplateExportCommand, ExportJobApiResource>(
            context,
            new StartTemplateExportCommand { IdempotencyKey = key is null ? null : IdempotencyKey.Parse(key), NameFilter = "x" },
            options);

        return sent!;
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

    private static Blueprint.Runtime.Exec.ApiOperationContext WithCaller(Blueprint.Runtime.Exec.ApiOperationContext context, string id)
    {
        context.UserAuthorisationContext = new Caller(id);

        return context;
    }

    private static Blueprint.Runtime.Exec.ApiOperationContext WithPrincipal(Blueprint.Runtime.Exec.ApiOperationContext context, string id)
    {
        // As the host does: it copies the HTTP request's user into the context.
        context.UserPrincipal = context.HttpContext!.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, id)],
            authenticationType: "Bearer"));

        return context;
    }

    // A context whose caller the host authenticated, as every forward that sends a key has.
    private Blueprint.Runtime.Exec.ApiOperationContext ContextFor<TOperation>()
    {
        var context = this._contexts.For<TOperation>();
        context.UserPrincipal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "caller-1")],
            authenticationType: "Bearer"));

        return context;
    }

    private Blueprint.Runtime.Exec.ApiOperationContext WithHeader(string key)
    {
        var context = this.ContextFor<AddGatewayTenantNoteCommand>();
        context.HttpContext!.Request.Headers["Idempotency-Key"] = key;

        return context;
    }

    private Blueprint.Runtime.Exec.ApiOperationContext InProcess(string key, string id)
    {
        var context = this.WithContextKey(key);
        context.HttpContext = null;
        context.UserPrincipal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, id)],
            authenticationType: "Bearer"));

        return context;
    }

    private Blueprint.Runtime.Exec.ApiOperationContext FromIssuer(string issuer)
    {
        var context = this.WithContextKey("key-1");
        context.UserPrincipal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "user-1", System.Security.Claims.ClaimValueTypes.String, issuer)],
            authenticationType: "Bearer"));

        return context;
    }

    private Blueprint.Runtime.Exec.ApiOperationContext WithContextKey(string key)
    {
        var context = this.ContextFor<AddGatewayTenantNoteCommand>();
        context.IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse(key);

        return context;
    }

    // Forwards a note for each text, one after another, and gives the key each sent.
    private async Task<List<string>> ForwardKeysAsync(Blueprint.Runtime.Exec.ApiOperationContext context, params string[] texts)
    {
        var sent = new List<string>();
        var client = CreateClient(request =>
        {
            sent.Add(request.Headers.GetValues("Idempotency-Key").Single());

            return Json(NoteJson);
        });

        foreach (var text in texts)
        {
            await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(context, new AddTenantNoteCommand { TenantId = "tenant-1", Text = text });
        }

        return sent;
    }

    private async Task<HttpRequestMessage> ForwardNoteAsync(
        Action<Blueprint.Runtime.Exec.ApiOperationContext> configure,
        CallOptions? options = null)
    {
        HttpRequestMessage? sent = null;
        var client = CreateClient(request =>
        {
            sent = request;

            return Json(NoteJson);
        });
        var context = this.ContextFor<AddGatewayTenantNoteCommand>();
        configure(context);

        await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(
            context,
            new AddTenantNoteCommand { TenantId = "tenant-1", Text = "hello" },
            options);

        return sent!;
    }

    // Services whose one resource authorization provider allows every caller, once it has done what is asked with the context it
    // is given.
    private static ServiceProvider JudgedBy(Func<ApiOperationContext, Task> judge)
    {
        return new ServiceCollection()
            .AddSingleton<IResourceAuthorizationProvider>(new ActingProvider(judge))
            .BuildServiceProvider();
    }

    // Forwards a note from the context under its caller's own credential, whatever its operation declares, and gives the key
    // sent, or null when none was.
    private static async Task<string?> ForwardKeyAsync(ApiOperationContext context)
    {
        string? sent = null;
        var client = CreateClient(request =>
        {
            sent = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null;

            return Json(NoteJson);
        });

        await client.ForwardAsync<AddTenantNoteCommand, TenantNoteApiResource>(
            context,
            new AddTenantNoteCommand { TenantId = "tenant-1", Text = "hello" },
            CallerAuthorizationCredential.FromContext(context),
            options: null,
            CancellationToken.None);

        return sent;
    }

    private sealed class ActingProvider(Func<ApiOperationContext, Task> judge) : IResourceAuthorizationProvider
    {
        public async ValueTask<ExecutionAllowed> AuthorizeAsync(
            ApiOperationContext operationContext,
            System.Security.Claims.ClaimsPrincipal principal,
            ResourceAuthorizationRequest request,
            CancellationToken cancellationToken)
        {
            await judge(operationContext);

            return ExecutionAllowed.Yes;
        }
    }

    private sealed class Caller(string id) : Blueprint.Authorization.IUserAuthorisationContext
    {
        public bool IsActive => true;

        public bool IsAnonymous => false;

        public string Id => id;

        public string? IdentityId => null;

        public string AccountId => "account-1";

        public string? Email => null;

        public string? Name => null;

        public void PopulateMetadata(Action<string, object> add)
        {
        }

        public void PopulateMetadata<TState>(Action<string, object, TState> add, TState state)
        {
        }
    }
}
