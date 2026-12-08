using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.App;

namespace Blueprint.SourceGenerator.Tests.Generators.AppDataModel;

public partial class AppDataModelSourceGeneratorTests
{
    public const string SnapshotsFolder = "Generators/App/Snapshots/";

    [Fact]
    public async Task When_not_partial_then_reports_diagnostic()
    {
        var source = """
                     [BlueprintAppScan]
                     public class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifyCompilationFailedAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_no_types_found_then_diagnostic_error()
    {
        var source = """
                     public class NotAnOperation {}

                     [BlueprintAppScan]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifyCompilationFailedAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_no_types_found_and_scan_allows_empty_then_generates_app_with_no_operations()
    {
        var source = """
                     public class NotAnOperation {}

                     [BlueprintAppScan(AllowEmpty = true)]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        var result = Compile(source);

        result.Diagnostics.Should().BeEmpty();
        await result.VerifySuccessAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_scan_allows_empty_and_finds_operations_then_registers_them()
    {
        var source = """
                     public class IncludedOperation : IOperation {
                        public static ApiOperationDescriptor Configure() => throw new System.NotImplementedException();
                     }

                     [BlueprintAppScan(AllowEmpty = true)]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifySuccessAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_another_scan_allows_empty_then_an_unmarked_scan_that_finds_nothing_still_reports_BP003()
    {
        // AllowEmpty belongs to the scan it is set on: it does not excuse a second scan pointed at the wrong assembly.
        var source = """
                     public class NotAnOperation {}

                     [BlueprintAppScan(AllowEmpty = true)]
                     [BlueprintAppScan(FromAssemblyOf = typeof(string))]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifyCompilationFailedAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_class_implements_IOperation_then_included()
    {
        var source = """
                     public class IncludedOperation : IOperation {
                        public static ApiOperationDescriptor Configure() => throw new System.NotImplementedException();
                     }

                     [BlueprintAppScan]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifySuccessAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_multiple_classes_implement_IOperation_then_included()
    {
        var source = """
                     public class IncludedOperation : IOperation {
                        public static ApiOperationDescriptor Configure() => throw new System.NotImplementedException();
                     }
                     
                     public class AnotherIncludedOperation : IOperation {
                        public static ApiOperationDescriptor Configure() => throw new System.NotImplementedException();
                     }

                     [BlueprintAppScan]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifySuccessAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_abstract_generic_base_with_concrete_subclass_then_only_concrete_is_registered()
    {
        var source = """
                     public abstract class OrderedPagedQuery<T> : IQuery<T>
                     {
                         public int PageSize { get; set; }
                         public int PageNumber { get; set; }
                     }

                     public partial class GetItemsQuery : OrderedPagedQuery<string>
                     {
                         public static ApiOperationDescriptor Configure() => throw new System.NotImplementedException();
                     }

                     [BlueprintAppScan]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifySuccessAsync(SnapshotsFolder);
    }

    [Fact]
    public async Task When_scan_attribute_has_error_type_then_reports_BP004()
    {
        var source = """
                     [BlueprintAppScan(FromAssemblyOf = typeof(NonExistentType))]
                     public partial class TestBlueprintApp : BlueprintApp
                     {
                     }
                     """;

        await Compile(source)
            .VerifyCompilationFailedAsync(SnapshotsFolder);
    }

    internal static GenerationResult Compile(string source)
    {
        return TestHelpers.Compile<AppDataModelSourceGenerator>("using Blueprint.Model;\nusing Blueprint.Model.Attributes;\n\nnamespace TestNamespace;\n\n" + source);
    }
}
