using AwesomeAssertions;
using Blueprint.HttpClient;
using Blueprint.Model;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators;

/// <summary>
/// Proves that an app whose only scan allows it to be empty, and finds no operations, is generated with an executor and
/// registers through <see cref="ServiceCollectionExtensions.AddBlueprintApi{TApp,TExec}"/> like any other app.
/// </summary>
/// <remarks>
/// Such a scan used to be the error BP003, so an app with no operations yet, such as one that only handles bus messages,
/// had no generated executor and registered an empty <see cref="BlueprintApp"/> by hand instead (#255).
/// </remarks>
public class EmptyAppRegistrationTests
{
    [Fact]
    public void An_app_whose_scan_allows_empty_registers_through_AddBlueprintApi_with_no_operations()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBlueprintApi<EmptyBlueprintApp, EmptyBlueprintAppExecutor>();
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<BlueprintApp>().Should().BeOfType<EmptyBlueprintApp>()
            .Which.Operations.Should().BeEmpty();
        sp.GetRequiredService<BlueprintAppExecutor>().Should().BeOfType<EmptyBlueprintAppExecutor>();
    }
}

/// <summary>
/// An app with no operations yet: its scan is of an assembly that declares none, standing in for a contract assembly
/// that has none yet.
/// </summary>
[BlueprintAppScan(FromAssemblyOf = typeof(BearerTokenCredential), AllowEmpty = true)]
public partial class EmptyBlueprintApp : BlueprintApp;
