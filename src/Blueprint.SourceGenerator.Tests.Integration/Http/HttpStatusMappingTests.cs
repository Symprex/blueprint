using System.ComponentModel.DataAnnotations;
using System.Net;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves <see cref="HttpOperationResultExecutor.GetStatusCode"/> names the status the executor writes for each result,
/// the expected statuses being those the executor's own switch has always written (RFC 9110 numbers, as literals).
/// </summary>
public sealed class HttpStatusMappingTests
{
    public static TheoryData<OperationResult, int> StatusesWrittenByTheExecutor()
    {
        return new TheoryData<OperationResult, int>
        {
        { new OkResult(new object()), 200 },
        { new CreatedResult(new object()), 201 },
        { new AcceptedResult(new object()), 202 },
        { new ConflictResult(new object()), 409 },
        { new NotFoundResult(new object()), 404 },
        { new HttpNoContentResult(), 204 },
        { new HttpAcceptedResult(), 202 },
        { StatusCodeResult.OK.Instance, 200 },
        { StatusCodeResult.Created.Instance, 201 },
        { StatusCodeResult.Accepted.Instance, 202 },
        { StatusCodeResult.NoContent.Instance, 204 },
        { StatusCodeResult.BadRequest.Instance, 400 },
        { StatusCodeResult.NotImplemented.Instance, 501 },
        { StatusCodeResult.ServiceUnavailable.Instance, 503 },
        { new RedirectResult("/elsewhere"), 302 },
        { new UnauthenticatedResult(), 401 },
        { new ForbiddenResult(), 403 },
        { new UnsupportedMediaTypeResult(), 415 },
        { new BindingFailureResult("bad"), 400 },
        { new ValidationFailedResult([new ValidationResult("bad", ["Name"])]), 422 },
        { new UnhandledExceptionResult(new InvalidOperationException("boom")), 500 },
        { new UnhandledExceptionResult(new ApiException("teapot", "t", null, 418)), 418 },
        { new PlainTextResult("hi", HttpStatusCode.Accepted), 202 },
        { new FileStreamResult(new MemoryStream(), "text/plain"), 200 },
        { new KeyOnlyResourceEventResult(ChangeType.Created, "e", "r"), 201 },
        { new KeyOnlyResourceEventResult(ChangeType.Updated, "e", "r"), 200 },
        { new KeyOnlyResourceEventResult(ChangeType.Deleted, "e", "r"), 204 },
        { new ResourceEventResult(ChangeType.Created, "e", "r", new object()), 201 },
        { new ResourceEventResult(ChangeType.Deleted, "e", "r", new object()), 204 },
        { new NotModifiedResult<string>("x"), 304 },
        { new ProxyResult(new HttpResponseMessage(HttpStatusCode.BadGateway)), 502 },
        { new ProxyResult(new HttpResponseMessage(HttpStatusCode.PartialContent)), 206 },
        };
    }

    [Theory]
    [MemberData(nameof(StatusesWrittenByTheExecutor))]
    public void GetStatusCode_gives_the_status_the_executor_writes(OperationResult result, int expected)
    {
        HttpOperationResultExecutor.GetStatusCode(result).Should().Be(expected);
    }

    [Fact]
    public async Task A_ProxyResult_is_written_with_the_downstream_status_GetStatusCode_gives_it()
    {
        // The executor writes a ProxyResult by executing it, not from its own switch, so this proves the two agree
        var app = new IntegrationTestBlueprintApp();
        var httpContext = new DefaultHttpContext();
        var context = new ApiOperationContext(new ServiceCollection().BuildServiceProvider(), app, app.FindOperation(typeof(AuditableQuery))!, CancellationToken.None)
        {
            HttpContext = httpContext,
        };
        var result = new ProxyResult(new HttpResponseMessage((HttpStatusCode)418));

        var written = await new HttpOperationResultExecutor().TryExecuteAsync(httpContext, context, result);

        written.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(418);
        HttpOperationResultExecutor.GetStatusCode(result).Should().Be(418);
    }

    [Fact]
    public void GetStatusCode_is_null_for_results_that_write_no_status_of_their_own()
    {
        HttpOperationResultExecutor.GetStatusCode(new NoResultOperationResult()).Should().BeNull();
        HttpOperationResultExecutor.GetStatusCode(HttpResponseAlreadyWrittenResult.Instance).Should().BeNull();
        HttpOperationResultExecutor.GetStatusCode(new HttpPipelineShortCircuitResult()).Should().BeNull();
    }
}
