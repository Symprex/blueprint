using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Auditing;
using Blueprint.Http;
using Blueprint.Model;
using Blueprint.Model.Attributes;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves that a deleted event raised with no resource, by <see cref="ResourceDeleted{TResource}.ForHref"/> or a deleted
/// definition's <c>New(href)</c>, takes its href from the URL it was given, and that any other event with no data still takes
/// it from its operation.
/// </summary>
/// <remarks>
/// The command's own <c>Id</c> never names the widget whose URL a test gives, so an href made from the command instead of
/// the URL is a different one.
/// </remarks>
public sealed class ResourceEventForHrefTests
{
    /// <summary>The base URI of every request: the public host, the path base and the API's base path.</summary>
    private const string BaseUri = "http://api.example.test/partners/api/";

    private static readonly ResourceEventDefinitionFactory<HrefWidgetApiResource> _widgetEvents = ResourceEventDefinition.For<HrefWidgetApiResource>();

    [Fact]
    public async Task A_deleted_event_given_the_url_its_query_generates_has_no_data_and_that_url_under_the_requests_base_uri()
    {
        var answer = await DeleteAsync(static () => ResourceDeleted<HrefWidgetApiResource>.ForHref(WidgetUrl("widget-1")));

        answer.Body.GetProperty("eventId").GetString().Should().Be("hrefWidget.deleted");
        answer.Body.GetProperty("changeType").GetString().Should().Be("Deleted");
        answer.Body.GetProperty("resourceObject").GetString().Should().Be("hrefWidget");
        answer.Body.TryGetProperty("data", out _).Should().BeFalse("the event carries no resource");
        answer.Href.Should().Be(BaseUri + "href-events/widgets/widget-1");
        answer.AuditedHrefs.Should().Equal([BaseUri + "href-events/widgets/widget-1"], "the event is audited with the href it is answered with");
        answer.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_definition_given_a_url_makes_its_own_event_with_that_url_under_the_requests_base_uri()
    {
        var answer = await DeleteAsync(static () => _widgetEvents.Deleted("purged").New(WidgetUrl("widget-1"), new Dictionary<string, object> { ["reason"] = "expired" }));

        answer.Body.GetProperty("eventId").GetString().Should().Be("hrefWidget.purged");
        answer.Body.GetProperty("changeType").GetString().Should().Be("Deleted");
        answer.Body.GetProperty("metadata").GetProperty("reason").GetString().Should().Be("expired");
        answer.Body.TryGetProperty("data", out _).Should().BeFalse("the event carries no resource");
        answer.Href.Should().Be(BaseUri + "href-events/widgets/widget-1");
        answer.AuditedHrefs.Should().Equal(BaseUri + "href-events/widgets/widget-1");
    }

    [Theory]
    [InlineData("/href-events/widgets/widget-1", BaseUri + "href-events/widgets/widget-1")]
    [InlineData(null, null)]
    public async Task A_deleted_definition_whose_mapper_takes_a_string_takes_a_url_named_href(string? url, string? expected)
    {
        // Passed by position, the string would be the mapper's argument.
        var events = ResourceEventDefinition.For<HrefWidgetApiResource, string>(static _ => throw new InvalidOperationException("The URL was mapped."));

        var answer = await DeleteAsync(() => events.Deleted().New(href: url));

        answer.Body.TryGetProperty("data", out _).Should().BeFalse("the event carries no resource");
        answer.Href.Should().Be(expected);
        answer.Warnings.Should().HaveCount(url is null ? 1 : 0, "only a URL that could not be made is warned about");
    }

    [Theory]
    [InlineData("https://other.example.test/widgets/widget-1")]
    [InlineData("http://other.example.test/widgets/widget-1?part=a%2Fb")]
    [InlineData("HTTPS://other.example.test/widgets/widget-1")]
    public async Task An_absolute_url_is_kept_as_it_was_given(string url)
    {
        // What IApiLinkGenerator.CreateUrl gives for an operation with no generated Http class.
        var answer = await DeleteAsync(() => ResourceDeleted<HrefWidgetApiResource>.ForHref(url));

        answer.Href.Should().Be(url);
        answer.AuditedHrefs.Should().Equal(url);
    }

    [Theory]
    [InlineData("href-events/widgets/widget-1")]
    [InlineData("/href-events/widgets/widget-1")]
    [InlineData("//href-events/widgets/widget-1")]
    public async Task Any_other_url_is_joined_to_the_base_uri_with_one_slash(string url)
    {
        var answer = await DeleteAsync(() => ResourceDeleted<HrefWidgetApiResource>.ForHref(url));

        answer.Href.Should().Be(BaseUri + "href-events/widgets/widget-1");
    }

    [Fact]
    public async Task A_null_url_gives_no_href_and_a_warning_rather_than_one_made_from_the_command()
    {
        // BuildUrl answers null when it cannot fill a placeholder. The command has an Id, so a fallback to it would give the
        // event the href of a widget that was not deleted.
        var answer = await DeleteAsync(static () => ResourceDeleted<HrefWidgetApiResource>.ForHref(null));

        answer.Body.TryGetProperty("href", out _).Should().BeFalse("no href is written for a URL that could not be made");
        answer.AuditedHrefs.Should().ContainSingle().Which.Should().BeNull();
        answer.Warnings.Should().ContainSingle().Which.Should().Contain(typeof(HrefWidgetApiResource).FullName).And.Contain("null");
    }

    [Fact]
    public async Task A_resource_type_with_no_self_link_takes_the_url_it_was_given_with_no_warning()
    {
        var answer = await DeleteAsync(static () => ResourceDeleted<HrefUnlinkedApiResource>.ForHref("/unlinked/unlinked-1"));

        answer.Href.Should().Be(BaseUri + "unlinked/unlinked-1");
        answer.Warnings.Should().BeEmpty("the event needs no self link");
    }

    [Theory]
    [InlineData("/href-events/widgets/widget-1", BaseUri + "href-events/widgets/widget-1")]
    [InlineData(null, null)]
    public async Task An_href_set_directly_beside_the_given_url_is_replaced(string? url, string? expected)
    {
        var answer = await DeleteAsync(() =>
        {
            var deleted = ResourceDeleted<HrefWidgetApiResource>.ForHref(url);
            deleted.Href = "https://inner.example.test/widgets/widget-1";

            return deleted;
        });

        answer.Href.Should().Be(expected);
        answer.AuditedHrefs.Should().ContainSingle().Which.Should().Be(expected);
    }

    [Fact]
    public async Task An_event_with_no_data_and_no_given_url_takes_its_href_from_its_operation()
    {
        // As an event read from an inner service, which a deletion's carries no resource in (Symprex/blueprint#188).
        var answer = await DeleteAsync(static () => new ResourceDeleted<HrefWidgetApiResource>(new HrefWidgetApiResource()) { Data = null });

        answer.Href.Should().Be(BaseUri + "href-events/widgets/from-the-command");
    }

    [Theory]
    [InlineData("/href-events/widgets/widget-1", null)]
    [InlineData("https://other.example.test/widgets/widget-1", "https://other.example.test/widgets/widget-1")]
    public async Task Outside_a_request_a_relative_url_gives_no_href_and_an_absolute_one_is_kept(string url, string? expected)
    {
        // There is no base URI to make a relative one absolute under, and one guessed would be audited as though it were real.
        var sink = new RecordingSink();
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IResourceEventAuditSink>(sink)
            .AddSingleton(new RaisedEvent(() => ResourceDeleted<HrefWidgetApiResource>.ForHref(url)))
            .AddIntegrationTestBlueprintApi()
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var app = provider.GetRequiredService<IntegrationTestBlueprintApp>();
        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(typeof(RaiseEventOutsideARequestCommand)), CancellationToken.None)
        {
            SkipAuthorisation = true,
        };

        var result = await provider.GetRequiredService<BlueprintAppExecutor>().GetPipeline(typeof(RaiseEventOutsideARequestCommand)).ExecuteAsync(context);

        result.Should().BeAssignableTo<ResourceEvent>("the pipeline raised: {0}", (result as UnhandledExceptionResult)?.Exception.ToString())
            .Which.Href.Should().Be(expected);
        sink.Hrefs.Should().ContainSingle().Which.Should().Be(expected);
    }

    [Fact]
    public void The_given_url_is_never_written_before_it_is_made_an_href()
    {
        var deleted = ResourceDeleted<HrefWidgetApiResource>.ForHref("/href-events/widgets/widget-1");

        deleted.Href.Should().BeNull();
        JsonSerializer.Serialize(deleted).Should().NotContain("href-events");
    }

    [Theory]
    [InlineData(ResourceEventChangeType.Created)]
    [InlineData(ResourceEventChangeType.Updated)]
    public void A_definition_of_any_other_change_refuses_a_url(ResourceEventChangeType changeType)
    {
        // A created or updated event carries its resource; only a deleted one has none to carry.
        var definition = new ResourceEventDefinition<HrefWidgetApiResource>(changeType, "hrefWidget.changed");

        var act = () => definition.New("/href-events/widgets/widget-1");

        act.Should().Throw<InvalidOperationException>().WithMessage($"*hrefWidget.changed*{changeType}*");
    }

    private static string? WidgetUrl(string id)
    {
        return GetHrefWidgetQuery.Http.BuildUrl(new GetHrefWidgetQuery { Id = id });
    }

    /// <summary>Sends the command that raises <paramref name="raise"/>'s event, to the app served under a path base and a public host.</summary>
    private static async Task<Answer> DeleteAsync(Func<ResourceEvent> raise)
    {
        var sink = new RecordingSink();
        var warnings = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ResourceEventWarnings(warnings));
        builder.Services
            .AddSingleton<IResourceEventAuditSink>(sink)
            .AddSingleton(new RaisedEvent(raise))
            .AddIntegrationTestBlueprintApi(static blueprint => blueprint
                .AddResourceAuthorizationProvider<PermitAllResourceAuthorizationProvider>()
                .ConfigureHttp(static options => options.PublicHost = "api.example.test"));

        await using var app = builder.Build();
        app.UsePathBase("/partners");
        app.MapBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>("api/");
        await app.StartAsync();

        using var client = new System.Net.Http.HttpClient { BaseAddress = new Uri(app.Urls.First().TrimEnd('/') + "/") };
        using var response = await client.DeleteAsync("partners/api/href-events/raised/from-the-command");
        var text = await response.Content.ReadAsStringAsync();
        await app.StopAsync();

        ((int)response.StatusCode).Should().Be(200, text);
        using var body = JsonDocument.Parse(text);

        return new Answer(body.RootElement.Clone(), [.. sink.Hrefs], [.. warnings]);
    }

    /// <summary>What a caller, the audit sink and the log were given for the event.</summary>
    /// <param name="Body">The response's body.</param>
    /// <param name="AuditedHrefs">The href of each audited event, when it was audited.</param>
    /// <param name="Warnings">The warnings logged about resource events.</param>
    private sealed record Answer(JsonElement Body, IReadOnlyList<string?> AuditedHrefs, IReadOnlyList<string> Warnings)
    {
        public string? Href => this.Body.TryGetProperty("href", out var href) ? href.GetString() : null;
    }

    private sealed class RecordingSink : IResourceEventAuditSink
    {
        public ConcurrentQueue<string?> Hrefs { get; } = new();

        public Task RecordAsync(string eventId, string resourceId, OperationResult handlerResult, ApiOperationContext context, CancellationToken cancellationToken)
        {
            this.Hrefs.Enqueue(((ResourceEvent)handlerResult).Href);

            return Task.CompletedTask;
        }
    }

    private sealed class ResourceEventWarnings(ConcurrentQueue<string> warnings) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName)
        {
            return categoryName == typeof(ResourceEvent).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= LogLevel.Warning;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                warnings.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>The event a test has its command raise.</summary>
/// <param name="Raise">Makes the event.</param>
public sealed record RaisedEvent(Func<ResourceEvent> Raise);

/// <summary>Raises the event a test gives it, on a request.</summary>
[AllowAnonymous]
[RootLink("/href-events/raised/{Id}")]
[HttpDelete]
public partial class RaiseEventCommand : ICommand<ResourceEvent>
{
    public string Id { get; set; } = null!;

    public static ResourceEvent Handle(RaiseEventCommand command, RaisedEvent raised)
    {
        return raised.Raise();
    }
}

/// <summary>Raises the event a test gives it, from outside a request.</summary>
public partial class RaiseEventOutsideARequestCommand : ICommand<ResourceEvent>
{
    public static ResourceEvent Handle(RaiseEventOutsideARequestCommand command, RaisedEvent raised)
    {
        return raised.Raise();
    }
}
