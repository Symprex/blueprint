using System.Collections.Immutable;
using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Model;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Blueprint.SourceGenerator.Tests.Integration.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blueprint.SourceGenerator.Tests.Integration.Authorization;

/// <summary>
/// A gateway's link hidden because the inner service did not write its own says so in the trace log, naming the service's
/// client, as nothing in the gateway's own checks explains it.
/// </summary>
public sealed class UpstreamLinkVisibilityAuthoriserTests
{
    [Theory]
    [InlineData("""{"$links":{"self":{"href":"http://inner/1"}}}""", false)]
    [InlineData("""{"$links":{"archive":{"href":"http://inner/1/archive"}}}""", true)]
    public async Task A_hidden_link_is_logged_with_the_service_rel_type_and_operation(string json, bool shown)
    {
        var logger = new RecordingLogger();
        var descriptor = new ApiOperationDescriptor(typeof(GetFormLevelValidationQuery), "Archive", "test");
        descriptor.SetFeatureData(new UpstreamLinkGateFeatureData(
            typeof(UpstreamClient),
            ImmutableDictionary<Type, ImmutableArray<string>>.Empty.Add(typeof(UpstreamGatedTestApiResource), ["archive"])));
        var resource = JsonSerializer.Deserialize<UpstreamGatedTestApiResource>(json, JsonSerializerOptions.Web)!;
        await using var services = new ServiceCollection().BuildServiceProvider();
        var context = new ApiOperationContext(services, new IntegrationTestBlueprintApp(), descriptor, CancellationToken.None);

        var result = await new UpstreamLinkVisibilityAuthoriser(logger).CanShowLinkAsync(context, descriptor, resource);

        result.IsAllowed.Should().Be(shown);

        if (shown)
        {
            logger.Entries.Should().BeEmpty();

            return;
        }

        var (level, message) = logger.Entries.Should().ContainSingle().Subject;
        level.Should().Be(LogLevel.Trace);
        message.Should().Contain("upstream_client=UpstreamClient")
            .And.Contain("rel=archive")
            .And.Contain("resource_type=UpstreamGatedTestApiResource")
            .And.Contain("operation_type=GetFormLevelValidationQuery");
    }

    private sealed class UpstreamClient;

    private sealed class RecordingLogger : ILogger<UpstreamLinkVisibilityAuthoriser>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            this.Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

/// <summary>A resource a gated link is on.</summary>
public sealed partial class UpstreamGatedTestApiResource : ApiResource;
