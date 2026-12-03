namespace Blueprint.SourceGenerator.Tests;

/// <summary>
/// Tests that run <c>dotnet build</c> against projects referencing the Blueprint source projects. They share a collection
/// so they never build the same referenced projects at the same time.
/// </summary>
[CollectionDefinition(Name)]
public class RealBuildCollection
{
    /// <summary>
    /// The collection's name.
    /// </summary>
    public const string Name = "Real builds";

    /// <summary>
    /// Stops a child build from leaving MSBuild processes behind that hold the test's redirected output open.
    /// </summary>
    /// <remarks>
    /// When every reusable MSBuild worker node on the machine is busy, as it is while other builds run, a build starts
    /// fresh nodes. Those nodes inherited the build's standard output and error handles and stayed alive after the build
    /// exited, so whoever was reading that output never saw end-of-file and waited until the test timed out (#224).
    /// Without node reuse the nodes exit with the build. Without the MSBuild server or the shared compiler server, which
    /// the OpenAPI build-emission tests found inheriting the output the same way (#157), no build process outlives it.
    /// The settings are inherited, so they also reach a build that a child script runs.
    /// </remarks>
    /// <param name="startInfo">The child process to configure; it must not use shell execute.</param>
    public static void DisableLongLivedBuildProcesses(System.Diagnostics.ProcessStartInfo startInfo)
    {
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        startInfo.Environment["UseSharedCompilation"] = "false";
    }
}
