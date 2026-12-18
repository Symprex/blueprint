using AwesomeAssertions;
using Blueprint.SourceGenerator.Generators.ApiResources;

namespace Blueprint.SourceGenerator.Tests.Generators.ApiResource
{
    public class ApiResourceSourceGeneratorTests
    {
        private const string SnapshotsFolder = "Generators/ApiResource/Snapshots/";

        [Fact]
        public async Task When_not_partial_then_reports_diagnostic()
        {
            var source = """
                         public class Test : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessWithDiagnosticsAsync(SnapshotsFolder, "BP001");
        }

        [Fact]
        public async Task When_partial_and_no_suffix_then_implements_correctly()
        {
            var source = """
                         public partial class Test : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_and_ends_Resource_then_implements_correctly()
        {
            var source = """
                         public partial class TestResource : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_and_ends_DTO_then_implements_correctly()
        {
            var source = """
                         public partial class TestDTO : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_and_ends_ApiResource_then_implements_correctly()
        {
            var source = """
                         public partial class TestApiResource : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_and_compound_word_then_implements_correctly()
        {
            var source = """
                         public partial class UserMembershipApiResource : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_and_inheritance_chain_then_implements_correctly()
        {
            var source = """
                         public abstract class BaseResource : ApiResource
                         {
                         }
                     
                         public partial class UserMembershipApiResource : BaseResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_list_then_implements_correctly()
        {
            var source = """
                         public partial class TestApiResource : ApiResource, IApiResourceCollection
                         {
                            public System.Collections.Generic.IEnumerable<object> GetEnumerable() 
                            {
                                throw new System.NotImplementedException();
                            }
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public void When_non_partial_but_inherits_concrete_Object_then_no_diagnostic()
        {
            // TenantPagedApiResource<T> extends PagedApiResource<T> which provides concrete Object override.
            // The generator should skip this class entirely — no diagnostic, no source output.
            var source = """
                         public class TenantPagedApiResource<T> : PagedApiResource<T> where T : ApiResource
                         {
                             public string TenantId { get; set; }
                         }
                         """;

            var result = Compile(source, assertCacheability: false);

            result.Diagnostics.Where(d => d.Id == "BP001").Should().BeEmpty(
                "a non-partial class that inherits a concrete Object from its base should not report BP001");
            result.Output.Should().BeEmpty(
                "no Object override should be generated when the base chain already provides one");
        }

        [Fact]
        public async Task When_has_ResourceObjectName_attribute_then_uses_explicit_name()
        {
            var source = """
                         [Blueprint.Model.Attributes.ResourceObjectName("importRun")]
                         public partial class GatewayImportRunApiResource : ApiResource
                         {
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_has_JsonSchema_attribute_then_uses_camelize_name()
        {
            // Define a mock NJsonSchema.Annotations.JsonSchemaAttribute for test compilation
            var source = """
                         namespace NJsonSchema.Annotations
                         {
                             [System.AttributeUsage(System.AttributeTargets.Class)]
                             public class JsonSchemaAttribute : System.Attribute
                             {
                                 public JsonSchemaAttribute(string name) { Name = name; }
                                 public string Name { get; }
                             }
                         }

                         namespace TestNamespace
                         {
                             [NJsonSchema.Annotations.JsonSchema("ImportRun")]
                             public partial class GatewayImportRunApiResource : Blueprint.Model.ApiResource
                             {
                             }
                         }
                         """;

            await TestHelpers.Compile<ApiResourceSourceGenerator>("using Blueprint.Model;\n\n" + source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_partial_and_holds_resources_then_visits_each_property_that_may_hold_one()
        {
            // Every shape a resource can be held in, beside ones that cannot hold one or are never written.
            var source = """
                         public abstract class AuditedResource : ApiResource
                         {
                             public ActorResource? CreatedBy { get; set; }
                         }

                         public partial class ActorResource : ApiResource
                         {
                             public string Id { get; set; }
                         }

                         public class Address
                         {
                             public ActorResource? Resident { get; set; }

                             public Address? Previous { get; set; }

                             public string Street { get; set; }
                         }

                         public struct Coordinates
                         {
                             public double Latitude { get; set; }
                         }

                         public partial class OrderResource : AuditedResource
                         {
                             public string Id { get; set; }

                             public int Count { get; set; }

                             public System.DateTimeOffset Created { get; set; }

                             public ActorResource Customer { get; set; }

                             public System.Collections.Generic.List<ActorResource> Approvers { get; set; }

                             public ActorResource[] Watchers { get; set; }

                             public System.Collections.Generic.IReadOnlyDictionary<string, ActorResource> Contacts { get; set; }

                             public System.Collections.Generic.List<Address> Addresses { get; set; }

                             public Address? Shipping { get; set; }

                             public Coordinates? Location { get; set; }

                             public Expandable<ActorResource>? Owner { get; set; }

                             public ListApiResource<ActorResource> Reviewers { get; set; }

                             public object? Extra { get; set; }

                             public System.Collections.Generic.List<string> Tags { get; set; }

                             [System.Text.Json.Serialization.JsonIgnore]
                             public ActorResource? Hidden { get; set; }

                             [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
                             public ActorResource? Optional { get; set; }

                             public static ActorResource? Default { get; set; }

                             public ActorResource? this[int index] => null;
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_generic_and_holds_resources_then_visits_its_type_parameter_properties()
        {
            var source = """
                         public partial class EnvelopeResource<TItem, TValue> : ApiResource
                             where TItem : ApiResource
                             where TValue : struct
                         {
                             public TItem? Item { get; set; }

                             public System.Collections.Generic.List<TItem> Items { get; set; }

                             public TValue Value { get; set; }
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_implements_Object_and_holds_resources_then_only_visits_them()
        {
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public override string Object => "parent";

                             public ChildResource Child { get; set; }
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public void When_overrides_VisitNestedResources_then_does_not_generate_it()
        {
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public ChildResource Child { get; set; }

                             public override void VisitNestedResources(INestedResourceVisitor visitor)
                             {
                             }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Select(static tree => tree.ToString()).Should().NotContain(
                static text => text.Contains("VisitNestedResources", StringComparison.Ordinal),
                "the resource's own override stands");
        }

        [Fact]
        public async Task When_not_partial_and_holds_resources_then_reports_diagnostic()
        {
            // Without partial the generator cannot write the visit, so the resources it holds would never be linked.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class ParentResource : ApiResource
                         {
                             public override string Object => "parent";

                             public ChildResource Child { get; set; }
                         }
                         """;

            await Compile(source)
                .VerifySuccessWithDiagnosticsAsync(SnapshotsFolder, "BP014");
        }

        private static GenerationResult Compile(string source, bool assertCacheability = true)
        {
            return TestHelpers.Compile<ApiResourceSourceGenerator>("using Blueprint.Model;\n\nnamespace TestNamespace;\n\n" + source, assertCacheability);
        }
    }
}
