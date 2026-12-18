using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Http;
using Blueprint.SourceGenerator.Sample;
using Blueprint.SourceGenerator.Sample.Contract.Api;
using Blueprint.Validation;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// Tests that <see cref="BlueprintHttpClient{TApp}"/> correctly resolves URLs and HTTP methods
/// from operation descriptors, serializes operation bodies, and handles response status codes
/// (200, 204, 404, 422) into the expected types or exceptions.
/// </summary>
public sealed class BlueprintHttpClientTests : IClassFixture<SampleAppFixture>
{
    private readonly SampleAppFixture _fixture;

    public BlueprintHttpClientTests(SampleAppFixture fixture)
    {
        this._fixture = fixture;
    }

    [Fact]
    public async Task SendAsync_get_query_sends_get_request_to_correct_url()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[],"totalItems":0}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync<JsonElement>(new SearchTemplatesQuery { Q = "hello", Page = 1, PageSize = 10 });

        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Get);
        captured.RequestUri!.PathAndQuery.Should().Contain("/templates/search");
        captured.RequestUri.Query.Should().Contain("q=hello", "query string properties should be appended for GET");
        captured.RequestUri.Query.Should().Contain("page=1");
        captured.RequestUri.Query.Should().Contain("pageSize=10");
    }

    [Fact]
    public async Task SendAsync_post_command_sends_post_with_json_body()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    """{"id":"t-1","name":"My Template","htmlSource":"<p>Hi</p>","plainTextSource":"Hi","ownerId":"owner-1"}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<JsonElement>(
            new CreateTemplateCommand { Name = "My Template", HtmlSource = "<p>Hi</p>", PlainTextSource = "Hi" });

        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Post);
        captured.RequestUri!.PathAndQuery.Should().Contain("/templates");
        captured.Content.Should().NotBeNull("POST commands should have a JSON body");

        result.GetProperty("name").GetString().Should().Be("My Template");
    }

    [Fact]
    public async Task SendAsync_put_command_sends_put_to_url_with_id()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"t-42","name":"Updated","htmlSource":"<p>u</p>","plainTextSource":"u","ownerId":"owner-1"}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync<JsonElement>(
            new UpdateTemplateCommand { Id = "t-42", Name = "Updated", HtmlSource = "<p>u</p>", PlainTextSource = "u" });

        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Put);
        captured.RequestUri!.PathAndQuery.Should().Contain("/templates/t-42");
    }

    [Fact]
    public async Task SendAsync_delete_command_sends_delete_to_url_with_id()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync(new ArchiveTemplateCommand { Id = "t-99" });

        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Delete);
        captured.RequestUri!.PathAndQuery.Should().Contain("/templates/t-99");
    }

    [Fact]
    public async Task SendAsync_delete_command_sends_the_operation_as_its_JSON_body_and_no_query_string()
    {
        // Legacy's client built a DELETE's URL without the query string it gave a GET, and sent every method but GET its
        // operation as a JSON body (Signature365 8b40ecc961, Common.Core/Api/BlueprintHttpClient.cs:79, :88-91). A host reads
        // a DELETE's body as it reads any non-GET's (Blueprint.Http/MessagePopulation/HttpBodyMessagePopulationSource.cs:147).
        string? pathAndQuery = null;
        string? mediaType = null;
        string? body = null;
        var handler = new FakeHttpHandler(req =>
        {
            pathAndQuery = req.RequestUri!.PathAndQuery;
            mediaType = req.Content?.Headers.ContentType?.MediaType;
            body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync(new ArchiveTemplateCommand { Id = "t-99" });

        pathAndQuery.Should().Be("/templates/t-99");
        mediaType.Should().Be("application/json");
        body.Should().NotBeNull();
        using var document = JsonDocument.Parse(body!);
        document.RootElement.GetProperty("id").GetString().Should().Be("t-99");
    }

    // Legacy's client read a body only when it was JSON or text; a response with neither, a 204 among them, it read as a
    // StatusCodeResult of the response's status when the response type could hold one, and threw
    // InvalidOperationException("Could not understand the response of calling {operation}: {url}") for any other
    // (Signature365 8b40ecc961, Common.Core/Api/BlueprintHttpClient.cs:199-228).
    [Fact]
    public async Task SendAsync_204_no_content_for_a_type_that_holds_no_status_code_result_throws_as_legacy_did()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<TemplateApiResource>(new ArchiveTemplateCommand { Id = "t-1" });

        var exception = (await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Could not understand the response of calling ArchiveTemplateCommand: *templates/t-1")).Which;
        exception.Message.Should().NotContain("localhost", "the message names the path called, never the host");
    }

    [Fact]
    public async Task SendAsync_204_no_content_for_a_key_only_resource_event_returns_a_deleted_one()
    {
        // New-only: the host writes a deleted key-only event as an empty 204 (see the union tests, which read the host's own
        // write), so a call declaring one reads it as a union member is read.
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Runtime.Exec.KeyOnlyResourceEventResult>(new ArchiveTemplateCommand { Id = "t-1" });

        result.Should().NotBeNull().And.BeOfType<Runtime.Exec.KeyOnlyResourceEventResult>()
            .Which.ChangeType.Should().Be(Blueprint.Model.ChangeType.Deleted);
    }

    [Fact]
    public async Task SendAsync_204_no_content_for_a_status_code_result_returns_the_no_content_result()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = this._fixture.CreateClient(handler);

        (await client.SendAsync<Runtime.Exec.StatusCodeResult>(new ArchiveTemplateCommand { Id = "t-1" }))
            .Should().BeSameAs(Runtime.Exec.StatusCodeResult.NoContent.Instance, "legacy made a StatusCodeResult of the 204");
        (await client.SendAsync<object>(new ArchiveTemplateCommand { Id = "t-1" }))
            .Should().BeSameAs(Runtime.Exec.StatusCodeResult.NoContent.Instance, "an object holds a StatusCodeResult too");
    }

    // R112: legacy's client made a StatusCodeResult of any status whenever nothing else claimed the response and
    // StatusCodeResult was assignable to the response type (Signature365 8b40ecc961, Common.Core/Api/BlueprintHttpClient.cs
    // :199-225). Legacy's StatusCodeResult derived from HttpResult, so that covered HttpResult too. Here they are siblings,
    // so HttpResult needs its own status-only result. Live: Microsoft365.Gateway's
    // HandleGraphWebhookNotificationsCommand : ICommand<HttpResult> forwards Microsoft365's bodiless 202.
    [Fact]
    public async Task SendAsync_202_accepted_with_no_media_type_for_an_HttpResult_returns_a_status_only_result()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Blueprint.Http.HttpResult>(new ArchiveTemplateCommand { Id = "t-1" });

        result.Should().NotBeNull();
        result!.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task SendAsync_204_no_content_for_an_HttpResult_returns_a_status_only_result()
    {
        // Before R112 this threw: the 204 branch only checked the (unrelated, here) StatusCodeResult family.
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Blueprint.Http.HttpResult>(new ArchiveTemplateCommand { Id = "t-1" });

        result.Should().NotBeNull();
        result!.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // Before R112 these fell through to a JSON read of an empty, media-type-less body: only 204 was handled, and only for
    // the StatusCodeResult family, so a 202 for any of these three shapes threw a JSON exception instead.
    [Fact]
    public async Task SendAsync_202_accepted_with_no_media_type_for_object_returns_the_status_code_result_singleton()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var client = this._fixture.CreateClient(handler);

        (await client.SendAsync<object>(new ArchiveTemplateCommand { Id = "t-1" }))
            .Should().BeSameAs(Runtime.Exec.StatusCodeResult.Accepted.Instance);
    }

    [Fact]
    public async Task SendAsync_202_accepted_with_no_media_type_for_OperationResult_returns_the_status_code_result_singleton()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var client = this._fixture.CreateClient(handler);

        (await client.SendAsync<Blueprint.OperationResult>(new ArchiveTemplateCommand { Id = "t-1" }))
            .Should().BeSameAs(Runtime.Exec.StatusCodeResult.Accepted.Instance);
    }

    [Fact]
    public async Task SendAsync_202_accepted_with_no_media_type_for_the_base_StatusCodeResult_returns_the_status_code_result_singleton()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var client = this._fixture.CreateClient(handler);

        (await client.SendAsync<Runtime.Exec.StatusCodeResult>(new ArchiveTemplateCommand { Id = "t-1" }))
            .Should().BeSameAs(Runtime.Exec.StatusCodeResult.Accepted.Instance);
    }

    [Fact]
    public async Task SendAsync_200_json_body_for_object_still_reads_the_body_not_a_status_code_result()
    {
        // Guards the "no media type" branch's scope: a real JSON body for one of the shapes it also covers (object here)
        // must still be read as JSON, not diverted to a StatusCodeResult singleton.
        var handler = new FakeHttpHandler(static _ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"t-1"}""", Encoding.UTF8, "application/json"),
            });
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<object>(new ArchiveTemplateCommand { Id = "t-1" });

        // object also matches PlainTextResult's "assignable to TResponse" check when a content type is present — a
        // pre-existing, unrelated behaviour — but it must never be the StatusCodeResult.OK singleton the media-type-less
        // branch would give it.
        result.Should().NotBeSameAs(Runtime.Exec.StatusCodeResult.OK.Instance);
        result.Should().BeOfType<Runtime.Exec.PlainTextResult>();
    }

    [Fact]
    public async Task SendAsync_202_accepted_with_a_json_content_type_for_the_base_StatusCodeResult_does_not_shortcut_to_the_singleton()
    {
        // Guards the media-type-less scope from the other side: a real application/json body must never be short-circuited
        // to the StatusCodeResult.Accepted singleton just because the status matches one.
        var handler = new FakeHttpHandler(static _ =>
            new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<Runtime.Exec.StatusCodeResult>(new ArchiveTemplateCommand { Id = "t-1" });

        // The abstract StatusCodeResult cannot be deserialized from JSON — the point is that it tries, and fails that way,
        // rather than quietly returning StatusCodeResult.Accepted.Instance because the status happens to match.
        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task SendAsync_422_throws_validation_exception_with_errors()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.22","title":"Validation Failed","status":422,"errors":{"Name":["Name is required."]}}""",
                Encoding.UTF8,
                "application/problem+json"),
        });

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<TemplateApiResource>(
            new CreateTemplateCommand { HtmlSource = "<p>x</p>" });

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Errors.Should().ContainKey("Name");
    }

    // Legacy read a 422 as a ValidationProblemDetails (Signature365 8b40ecc961, Common.Core/Api/BlueprintHttpClient.cs:125-135),
    // whose converter took the errors from the member named exactly "errors" (Blueprint.Http/ValidationProblemDetailsJsonConverter.cs:13,
    // :30) into a dictionary it had made empty (:20-21), and threw a ValidationException of that dictionary whatever it held
    // (:129-131), or, for a JSON null, a response_empty ApiException (:134).
    [Theory]
    [InlineData("""{"title":"Validation Failed","status":422,"Errors":{"Name":["Name is required."]}}""")]
    [InlineData("""{"title":"Validation Failed","status":422,"ERRORS":{"Name":["Name is required."]}}""")]
    [InlineData("""{"title":"Validation Failed","status":422,"detail":"Only a detail"}""")]
    public async Task SendAsync_422_without_an_errors_member_of_that_exact_name_throws_a_validation_exception_with_no_errors(string body)
    {
        var client = this._fixture.CreateClient(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
        }));

        var act = () => client.SendAsync<TemplateApiResource>(new CreateTemplateCommand { HtmlSource = "<p>x</p>" });

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Errors.Should().BeEmpty();
    }

    // Symprex/blueprint#235: a 422 that is a problem of its own (an operation's ApiExceptionFactory with status 422, the
    // idempotency store's idempotency_key_reused) is not a validation failure, and reading it as one dropped its type.
    [Fact]
    public async Task SendAsync_422_plain_problem_throws_a_blueprint_api_exception_carrying_its_type()
    {
        const string body = """{"type":"idempotency_key_reused","title":"Idempotency key reused for a different request","status":422,"detail":"The key was used for another request.","key":"k-1"}""";
        var client = this._fixture.CreateClient(new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
        }));

        var act = () => client.SendAsync<TemplateApiResource>(new CreateTemplateCommand { HtmlSource = "<p>x</p>" });

        var ex = (await act.Should().ThrowAsync<BlueprintApiException>()).Which;
        ex.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        ex.HttpStatus.Should().Be(422);
        ex.Type.Should().Be("idempotency_key_reused");
        ex.Title.Should().Be("Idempotency key reused for a different request");
        ex.Detail.Should().Be("The key was used for another request.");
        ex.Extensions.Should().ContainKey("key").WhoseValue.Should().Be("k-1");
        ex.ResponseBody.Should().Be(body);
    }

    // The errors decide it: a body with an errors member is a validation failure whatever type it names.
    [Fact]
    public async Task SendAsync_422_with_errors_is_a_validation_exception_whatever_its_type()
    {
        var client = this._fixture.CreateClient(new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"type":"template_rejected","title":"Rejected","status":422,"errors":{"Name":["Name is required."]}}""",
                Encoding.UTF8,
                "application/problem+json"),
        }));

        var act = () => client.SendAsync<TemplateApiResource>(new CreateTemplateCommand { HtmlSource = "<p>x</p>" });

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().ContainKey("Name");
    }

    // Without errors, a type is the problem's own, even one a validation problem names: the client keeps no list of
    // validation types, as every validation problem a host writes has errors.
    [Fact]
    public async Task SendAsync_422_naming_a_validation_type_without_errors_keeps_that_type()
    {
        var client = this._fixture.CreateClient(new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"type":"https://tools.ietf.org/html/rfc4918#section-11.2","title":"Unprocessable Entity","status":422}""",
                Encoding.UTF8,
                "application/problem+json"),
        }));

        var act = () => client.SendAsync<TemplateApiResource>(new CreateTemplateCommand { HtmlSource = "<p>x</p>" });

        var ex = (await act.Should().ThrowAsync<BlueprintApiException>()).Which;
        ex.Type.Should().Be("https://tools.ietf.org/html/rfc4918#section-11.2");
        ex.Title.Should().Be("Unprocessable Entity");
    }

    [Fact]
    public async Task SendAsync_422_whose_body_is_null_throws_a_response_empty_api_exception()
    {
        var client = this._fixture.CreateClient(new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("null", Encoding.UTF8, "application/problem+json"),
        }));

        var act = () => client.SendAsync<TemplateApiResource>(new CreateTemplateCommand { HtmlSource = "<p>x</p>" });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.Type.Should().Be("response_empty");
        ex.Which.Title.Should().Be("Response deserialisation failed");
        ex.Which.Detail.Should().Be("The validation error response could not be deserialised");
        ex.Which.HttpStatus.Should().Be(502);
    }

    [Fact]
    public async Task SendAsync_404_throws_blueprint_api_exception()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("Not Found", Encoding.UTF8, "text/plain"),
        });

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<JsonElement>(new GetTemplateQuery { Id = "missing" });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SendAsync_500_throws_blueprint_api_exception()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("Internal Server Error", Encoding.UTF8, "text/plain"),
        });

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<object>(new SearchTemplatesQuery { Q = "x", Page = 1, PageSize = 5 });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task SendAsync_void_with_success_does_not_throw()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync(new ArchiveTemplateCommand { Id = "t-1" });

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SendAsync_void_with_error_throws_api_exception()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("Forbidden", Encoding.UTF8, "text/plain"),
        });

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync(new ArchiveTemplateCommand { Id = "t-1" });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public void Constructor_throws_when_httpClient_is_null()
    {
        var act = () => new BlueprintHttpClient<SampleBlueprintApp>(null!, this._fixture.App);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_throws_when_app_is_null()
    {
        var act = () => new BlueprintHttpClient<SampleBlueprintApp>(new System.Net.Http.HttpClient(), null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task SendAsync_catch_all_route_preserves_slashes_in_url()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"content":"ok"}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync<JsonElement>(new GetFolderContentsQuery { FolderPath = "UK/Marketing/Archive" });

        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Get);
        captured.RequestUri!.PathAndQuery.Should().Contain(
            "UK/Marketing/Archive",
            "catch-all route parameter should NOT URL-encode slashes");
        captured.RequestUri.PathAndQuery.Should().NotContain(
            "%2F",
            "slashes in catch-all parameters must be preserved, not percent-encoded");
    }

    [Fact]
    public async Task SendAsync_with_CallOptions_ModifyRequest_adds_custom_header()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[],"totalItems":0}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync<JsonElement>(
            new SearchTemplatesQuery { Q = "test", Page = 1, PageSize = 5 },
            new CallOptions
            {
                ModifyRequest = req => req.Headers.Add("X-Custom-Trace", "test-trace-id"),
            });

        captured.Should().NotBeNull();
        captured!.Headers.Contains("X-Custom-Trace").Should().BeTrue("CallOptions.ModifyRequest should fire before sending");
        captured.Headers.GetValues("X-Custom-Trace").Should().ContainSingle().Which.Should().Be("test-trace-id");
    }

    [Fact]
    public async Task SendAsync_void_with_CallOptions_ModifyRequest_adds_custom_header()
    {
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var client = this._fixture.CreateClient(handler);

        await client.SendAsync(
            new ArchiveTemplateCommand { Id = "t-1" },
            new CallOptions
            {
                ModifyRequest = req => req.Headers.Add("X-Request-Id", "abc-123"),
            });

        captured.Should().NotBeNull();
        captured!.Headers.Contains("X-Request-Id").Should().BeTrue("void SendAsync should also support CallOptions");
        captured.Headers.GetValues("X-Request-Id").Should().ContainSingle().Which.Should().Be("abc-123");
    }

    [Fact]
    public async Task SendAsync_with_null_CallOptions_does_not_throw()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"items":[],"totalItems":0}""", Encoding.UTF8, "application/json"),
        });

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<JsonElement>(
            new SearchTemplatesQuery { Q = "test", Page = 1, PageSize = 5 },
            options: null);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SendResourceEventAsync_extracts_resource_from_data_property()
    {
        var envelope = """
        {
            "$object": "event",
            "eventId": "template.created",
            "changeType": "Created",
            "resourceObject": "template",
            "href": "/templates/tmpl-1",
            "data": {
                "id": "tmpl-1",
                "name": "Test Template",
                "htmlSource": "<p>Hello</p>",
                "plainTextSource": "Hello"
            }
        }
        """;

        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/json"),
        });

        var client = this._fixture.CreateClient(handler);

        var resource = await client.SendResourceEventAsync<TemplateApiResource>(
            new CreateTemplateCommand { Name = "Test Template" });

        resource.Should().NotBeNull();
        resource!.Id.Should().Be("tmpl-1");
        resource.Name.Should().Be("Test Template");
        resource.HtmlSource.Should().Be("<p>Hello</p>");
    }

    [Fact]
    public async Task SendResourceEventEnvelopeAsync_returns_full_envelope_with_metadata()
    {
        var envelope = """
        {
            "$object": "event",
            "eventId": "template.updated",
            "changeType": "Updated",
            "resourceObject": "template",
            "href": "/templates/tmpl-2",
            "correlationId": "corr-abc-123",
            "data": {
                "id": "tmpl-2",
                "name": "Updated Template",
                "htmlSource": "<p>Updated</p>",
                "plainTextSource": "Updated"
            },
            "changedValues": {
                "name": "Old Name"
            },
            "metadata": {
                "userId": "user-1",
                "action": "bulk-edit"
            },
            "secureData": {
                "ipAddress": "10.0.0.1"
            }
        }
        """;

        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/json"),
        });

        var client = this._fixture.CreateClient(handler);

        var result = await client.SendResourceEventEnvelopeAsync<TemplateApiResource>(
            new UpdateTemplateCommand { Id = "tmpl-2", Name = "Updated Template" });

        result.Should().NotBeNull();
        result!.EventId.Should().Be("template.updated");
        result.ChangeType.Should().Be(ResourceEventChangeType.Updated);
        result.Href.Should().Be("/templates/tmpl-2");
        result.CorrelationId.Should().Be("corr-abc-123");
        result.Data.Should().NotBeNull();
        result.Data!.Id.Should().Be("tmpl-2");
        result.Data.Name.Should().Be("Updated Template");
        result.ChangedValues.Should().ContainKey("name");
        result.Metadata.Should().ContainKey("userId").WhoseValue.Should().Be("user-1");
        result.Metadata.Should().ContainKey("action").WhoseValue.Should().Be("bulk-edit");
        result.SecureData.Should().ContainKey("ipAddress").WhoseValue.Should().Be("10.0.0.1");
    }

    [Fact]
    public async Task SendResourceEventAsync_NoContent_returns_null()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var client = this._fixture.CreateClient(handler);

        var result = await client.SendResourceEventAsync<TemplateApiResource>(
            new ArchiveTemplateCommand { Id = "tmpl-1" });

        result.Should().BeNull();
    }

    [Fact]
    public async Task SendResourceEventEnvelopeAsync_NoContent_returns_null()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        var client = this._fixture.CreateClient(handler);

        var result = await client.SendResourceEventEnvelopeAsync<TemplateApiResource>(
            new ArchiveTemplateCommand { Id = "tmpl-1" });

        result.Should().BeNull();
    }

    [Fact]
    public async Task SendResourceEventAsync_legacy_content_property_is_supported()
    {
        // Some legacy endpoints use "content" instead of "data" for the resource payload
        var envelope = """
        {
            "$object": "event",
            "eventId": "template.created",
            "changeType": "Created",
            "content": {
                "id": "tmpl-3",
                "name": "Legacy Template",
                "htmlSource": "<p>Legacy</p>",
                "plainTextSource": "Legacy"
            }
        }
        """;

        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/json"),
        });

        var client = this._fixture.CreateClient(handler);

        var resource = await client.SendResourceEventAsync<TemplateApiResource>(
            new CreateTemplateCommand { Name = "Legacy Template" });

        resource.Should().NotBeNull();
        resource!.Id.Should().Be("tmpl-3");
        resource.Name.Should().Be("Legacy Template");
    }

    [Fact]
    public async Task SendAsync_StatusCodeResult_Accepted_returns_singleton_when_status_matches()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Runtime.Exec.StatusCodeResult.Accepted>(
            (Model.IOperation)new ArchiveTemplateCommand { Id = "t-1" });

        result.Should().BeSameAs(Runtime.Exec.StatusCodeResult.Accepted.Instance);
    }

    [Fact]
    public async Task SendAsync_StatusCodeResult_NoContent_returns_singleton_when_status_matches()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Runtime.Exec.StatusCodeResult.NoContent>(
            (Model.IOperation)new ArchiveTemplateCommand { Id = "t-1" });

        result.Should().BeSameAs(Runtime.Exec.StatusCodeResult.NoContent.Instance);
    }

    [Fact]
    public async Task SendAsync_StatusCodeResult_returns_default_when_status_does_not_match()
    {
        // Server returns 200 but we expect Accepted (202) — should return default
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Runtime.Exec.StatusCodeResult.Accepted>(
            (Model.IOperation)new SearchTemplatesQuery { Q = "x", Page = 1, PageSize = 5 });

        result.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_StatusCodeResult_error_response_still_throws()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("Forbidden", Encoding.UTF8, "text/plain"),
        });

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<Runtime.Exec.StatusCodeResult.Accepted>(
            (Model.IOperation)new ArchiveTemplateCommand { Id = "t-1" });

        await act.Should().ThrowAsync<BlueprintApiException>();
    }

    [Fact]
    public async Task SendAsync_PlainTextResult_returns_text_with_content_type()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("BEGIN:VCARD\nFN:John Doe\nEND:VCARD", Encoding.UTF8, "text/vcard"),
        });

        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Runtime.Exec.PlainTextResult>(
            (Model.IOperation)new SearchTemplatesQuery { Q = "vcard", Page = 1, PageSize = 1 });

        result.Should().NotBeNull();
        result!.Content.Should().Be("BEGIN:VCARD\nFN:John Doe\nEND:VCARD");
        result.ContentType.Should().Be("text/vcard");
    }

    [Fact]
    public async Task SendAsync_timeout_throws_BlueprintApiException_with_RequestTimeout()
    {
        var handler = new FakeHttpHandler(static _ =>
            throw new TaskCanceledException("Timeout", new TimeoutException("Request timed out")));

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<string>(new SearchTemplatesQuery { Q = "slow", Page = 1, PageSize = 5 });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.RequestTimeout);
    }

    [Fact]
    public async Task SendAsync_connection_failure_throws_BlueprintApiException_with_InternalServerError()
    {
        var handler = new FakeHttpHandler(static _ =>
            throw new HttpRequestException("Connection refused"));

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync<string>(new SearchTemplatesQuery { Q = "down", Page = 1, PageSize = 5 });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task SendAsync_void_timeout_throws_BlueprintApiException_with_RequestTimeout()
    {
        var handler = new FakeHttpHandler(static _ =>
            throw new TaskCanceledException("Timeout", new TimeoutException("Request timed out")));

        var client = this._fixture.CreateClient(handler);

        var act = () => client.SendAsync(new ArchiveTemplateCommand { Id = "t-1" });

        var ex = await act.Should().ThrowAsync<BlueprintApiException>();
        ex.Which.StatusCode.Should().Be(HttpStatusCode.RequestTimeout);
    }

    [Fact]
    public async Task SendAsync_reads_a_StatusCodeResult_response_as_its_singleton()
    {
        var handler = new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var client = this._fixture.CreateClient(handler);

        var result = await client.SendAsync<Runtime.Exec.StatusCodeResult.Accepted>(
            (Model.IOperation)new ArchiveTemplateCommand { Id = "t-1" });

        result.Should().BeSameAs(Runtime.Exec.StatusCodeResult.Accepted.Instance);
    }

    [Fact]
    public async Task HttpClient_is_the_inner_client_so_a_default_header_set_through_it_is_sent_with_the_next_call()
    {
        // Legacy's client exposed its HttpClient (Signature365 Common.Core/Api/BlueprintHttpClient.cs:47-50), and
        // Signature365ProxyTests reads DefaultRequestHeaders.UserAgent from it.
        HttpRequestMessage? captured = null;
        var handler = new FakeHttpHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        });

        var client = this._fixture.CreateClient(handler);

        client.HttpClient.BaseAddress.Should().Be(new Uri("https://localhost"));

        client.HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Signature365-Test/1.0");

        await client.SendAsync<TemplateApiResource[]>(new SearchTemplatesQuery { Q = "compat", Page = 1, PageSize = 5 });

        captured.Should().NotBeNull();
        captured!.Headers.UserAgent.ToString().Should().Be("Signature365-Test/1.0");
    }
}
