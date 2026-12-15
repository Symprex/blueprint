using AwesomeAssertions;
using Blueprint.SourceGenerator.Sample;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Integration tests for programmatic dispatch via <see cref="BlueprintAppExecutor.ExecuteWithNewScopeAsync"/>.
/// </summary>
public class ExecuteWithNewScopeIntegrationTests
{
    [Fact]
    public async Task ExecuteWithNewScopeAsync_creates_scope_and_executes_pipeline()
    {
        // Arrange
        var app = new SampleBlueprintApp();
        var executor = new SampleBlueprintAppExecutor(NullLoggerFactory.Instance, app, NullServiceProvider.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        using var sp = services.BuildServiceProvider();

        var operation = new Blueprint.SourceGenerator.Sample.Contract.Api.GetTemplateQuery { Id = "exec-test" };

        // Act — execute the operation through a new scope
        var result = await executor.ExecuteWithNewScopeAsync(operation, sp);

        // Assert — we expect a result (the handler returns NotFound since there's no real data)
        result.Should().NotBeNull();
    }
}
