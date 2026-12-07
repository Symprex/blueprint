using System.Diagnostics;

namespace Blueprint.Model;

/// <summary>
/// Attribute to be added to a concrete instance of <See cref="BlueprintApp"/> to indicate types
/// to scan and register as operations
/// </summary>
[Conditional("CODE_ANALYSIS")]
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public class BlueprintAppScanAttribute : Attribute
{
    /// <summary>
    /// Set the assembly containing the given type as the source of types to register.
    /// If not specified, the assembly containing the method with this attribute will be used.
    /// </summary>
    public Type? FromAssemblyOf { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this scan may find no operations. When <see langword="false"/>, the
    /// default, a scan that finds no operations is the error BP003, because it is usually a scan pointed at the wrong
    /// assembly. Set it for an app that has no operations yet, such as one that only handles bus messages: the app and
    /// its executor are generated with no operations, so it registers through <c>AddBlueprintApi</c> like any other app
    /// and its first operation needs no change to that registration.
    /// </summary>
    public bool AllowEmpty { get; set; }
}
