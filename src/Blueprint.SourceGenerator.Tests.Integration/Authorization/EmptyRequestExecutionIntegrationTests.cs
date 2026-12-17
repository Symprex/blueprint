using System.Security.Claims;
using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Authorization;

/// <summary>
/// An operation run in process with its values already set and an empty request keeps those values, so a consumer's test can
/// ask its app's authorisers about any operation without writing a request for it.
/// </summary>
public class EmptyRequestExecutionIntegrationTests
{
    [Fact]
    public async Task An_operation_run_with_an_empty_request_reaches_its_authorisers_with_the_values_it_was_given()
    {
        // Arrange
        var reference = Guid.NewGuid();
        var payload = new Dictionary<string, string> { ["given"] = "payload" };
        var operation = new EmptyRequestCommand
        {
            Id = "given-id",
            Filter = "given-filter",
            Count = 7,
            Reference = reference,
            Token = "given-token",
            Session = "given-session",
            Note = "given-note",
            Payload = payload,
        };

        // Act
        var (result, authoriser) = await ExecuteAsync(operation, static _ => { });

        // Assert
        result.Should().BeOfType<ForbiddenResult>();
        authoriser.Asked.Should().BeSameAs(operation);
        operation.Id.Should().Be("given-id");
        operation.Filter.Should().Be("given-filter");
        operation.Count.Should().Be(7);
        operation.Reference.Should().Be(reference);
        operation.Token.Should().Be("given-token");
        operation.Session.Should().Be("given-session");
        operation.Note.Should().Be("given-note");
        operation.Payload.Should().BeSameAs(payload);
    }

    [Fact]
    public async Task A_value_the_request_carries_replaces_the_one_the_operation_was_given()
    {
        // Arrange
        var operation = new EmptyRequestCommand { Id = "given-id", Filter = "given-filter" };

        // Act
        var (_, authoriser) = await ExecuteAsync(operation, static request => request.RouteValues["Id"] = "request-id");

        // Assert
        authoriser.Asked.Should().BeSameAs(operation);
        operation.Id.Should().Be("request-id");
        operation.Filter.Should().Be("given-filter");
    }

    [Fact]
    public async Task An_operation_that_binds_a_value_fails_before_its_authorisers_when_it_has_no_HttpContext()
    {
        // Arrange
        var authoriser = new RefusingAuthoriser();
        await using var services = CreateServices(authoriser);
        var context = CreateContext(services, new EmptyRequestCommand { Id = "given-id" }, httpContext: null);

        // Act
        var result = await services.GetRequiredService<IntegrationTestBlueprintAppExecutor>().ExecuteAsync(context);

        // Assert
        result.Should().BeOfType<UnhandledExceptionResult>()
            .Which.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().StartWith("HttpContext is not available");
        authoriser.Asked.Should().BeNull();
    }

    private static async Task<(OperationResult Result, RefusingAuthoriser Authoriser)> ExecuteAsync(EmptyRequestCommand operation, Action<HttpRequest> configureRequest)
    {
        var authoriser = new RefusingAuthoriser();
        await using var services = CreateServices(authoriser);
        var httpContext = new DefaultHttpContext { RequestServices = services };
        configureRequest(httpContext.Request);

        var context = CreateContext(services, operation, httpContext);
        var result = await services.GetRequiredService<IntegrationTestBlueprintAppExecutor>().ExecuteAsync(context);

        return (result, authoriser);
    }

    private static ServiceProvider CreateServices(IApiAuthoriser authoriser)
    {
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IntegrationTestBlueprintApp>()
            .AddSingleton<IntegrationTestBlueprintAppExecutor>()
            .AddSingleton<IResourceAuthorizationProvider, PermitAllResourceAuthorizationProvider>()
            .AddSingleton(authoriser)
            .BuildServiceProvider();
    }

    private static ApiOperationContext CreateContext(IServiceProvider services, EmptyRequestCommand operation, HttpContext? httpContext)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "user-1")], "Test"));

        httpContext?.User = user;

        return new ApiOperationContext(services, services.GetRequiredService<IntegrationTestBlueprintApp>(), EmptyRequestCommand.Configure(), CancellationToken.None)
        {
            Operation = operation,
            UserPrincipal = user,
            HttpContext = httpContext,
        };
    }

    /// <summary>Records the operation it is asked about and refuses it, so no handler runs.</summary>
    private sealed class RefusingAuthoriser : IApiAuthoriser
    {
        public object? Asked { get; private set; }

        public bool AppliesTo(ApiOperationDescriptor descriptor)
        {
            return descriptor.OperationType == typeof(EmptyRequestCommand);
        }

        public Task<ExecutionAllowed> CanExecuteOperationAsync(ApiOperationContext operationContext, ApiOperationDescriptor descriptor, object operation)
        {
            this.Asked = operation;

            return Task.FromResult(ExecutionAllowed.No("Refused by the test", "Refused", ExecutionAllowedFailureType.Authorisation));
        }

        public Task<ExecutionAllowed> CanShowLinkAsync(ApiOperationContext operationContext, ApiOperationDescriptor descriptor, object resource)
        {
            return Task.FromResult(ExecutionAllowed.Yes);
        }
    }
}

/// <summary>A command with a property bound from each part of a request: route, query, header, cookie and JSON body.</summary>
[RootLink("/empty-request/{Id}")]
public partial class EmptyRequestCommand : ICommand<string>
{
    /// <summary>Gets or sets the value bound from the route.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the value bound from the query string.</summary>
    [FromQuery]
    public string? Filter { get; set; }

    /// <summary>Gets or sets a number bound from the query string, whose type has no null.</summary>
    [FromQuery]
    public int Count { get; set; }

    /// <summary>Gets or sets a parsed value bound from a header.</summary>
    [FromHeader("X-Empty-Request-Reference")]
    public Guid? Reference { get; set; }

    /// <summary>Gets or sets the value bound from a header.</summary>
    [FromHeader("X-Empty-Request-Token")]
    public string? Token { get; set; }

    /// <summary>Gets or sets the value bound from a cookie.</summary>
    [FromCookie("emptyRequestSession")]
    public string? Session { get; set; }

    /// <summary>Gets or sets a value bound from the JSON body.</summary>
    public string? Note { get; set; }

    /// <summary>Gets or sets a complex value bound from the JSON body.</summary>
    public Dictionary<string, string>? Payload { get; set; }

    /// <summary>Handles the command.</summary>
    /// <param name="operation">The command instance.</param>
    /// <returns>The command's id.</returns>
    public static Task<string> HandleAsync(EmptyRequestCommand operation)
    {
        return Task.FromResult(operation.Id);
    }
}
