using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Blueprint.SourceGenerator.Tests;

/// <summary>
/// Ensures Verify source-generator defaults are initialised once for the test assembly before any snapshot assertions run.
/// </summary>
public static partial class ModuleInitializer
{
    /// <summary>
    /// Boots the shared Verify configuration for this test assembly.
    /// </summary>
    [ModuleInitializer]
    public static void Init()
    {
        VerifySourceGenerators.Initialize();

        // Verify.SourceGenerators heads each generated file with its path, which Roslyn joins with the OS's directory
        // separator. The committed baselines were recorded on Windows, so on Linux the separators are put back to '\'
        // and the same baselines hold on both.
        if (Path.DirectorySeparatorChar == '/')
        {
            VerifierSettings.ScrubLinesWithReplace(line => GeneratedFileHeader().IsMatch(line) ? line.Replace('/', '\\') : line);
        }
    }

    // The header line alone: a path with no spaces, at least one separator, ending ".cs:".
    [GeneratedRegex(@"^[^\s/\\]+(/[^\s/\\]+)+\.cs:$")]
    private static partial Regex GeneratedFileHeader();
}
