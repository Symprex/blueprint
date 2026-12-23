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
        public async Task When_nested_in_partial_types_and_holds_resources_then_reopens_them()
        {
            // The override used to be written at namespace scope, where it declared a new class that overrode nothing.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public static partial class Outer<TKey>
                         {
                             public partial record struct Middle
                             {
                                 public partial class ParentResource : ApiResource
                                 {
                                     public override string Object => "parent";

                                     public ChildResource Child { get; set; }
                                 }
                             }
                         }
                         """;

            await Compile(source)
                .VerifySuccessAsync(SnapshotsFolder);
        }

        [Fact]
        public void When_nested_in_a_type_that_is_not_partial_and_holds_resources_then_reports_diagnostic_on_that_type()
        {
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class Outer
                         {
                             public partial class ParentResource : ApiResource
                             {
                                 public override string Object => "parent";

                                 public ChildResource Child { get; set; }
                             }
                         }
                         """;

            var result = Compile(source);

            var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BP014").Which;

            diagnostic.GetMessage().Should().Contain("'Outer' must be partial").And.Contain("properties of 'ParentResource'");
            diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
                .Should().Be("Outer", "the code fix makes the type the diagnostic points at partial");
        }

        [Fact]
        public void When_two_resources_differ_only_in_arity_then_each_gets_its_own_walk()
        {
            // Both walks used to be added under one hint name, which failed generation.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class Envelope<T> : ApiResource
                         {
                             public override string Object => "envelope";

                             public ChildResource Child { get; set; }
                         }

                         public partial class Envelope<T, U> : ApiResource
                         {
                             public override string Object => "envelope2";

                             public ChildResource Child { get; set; }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Count(static tree => tree.ToString().Contains("WalkChildren", StringComparison.Ordinal)).Should().Be(2);
        }

        [Fact]
        public void When_nested_in_a_type_whose_names_are_escaped_keywords_then_reopens_it_compilably()
        {
            // Symbol names drop the @, so the containing type used to be reopened as "partial class event<class>".
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public static partial class @event<@class>
                         {
                             public partial class ParentResource : ApiResource
                             {
                                 public override string Object => "parent";

                                 public ChildResource Child { get; set; }
                             }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
        }

        [Fact]
        public void When_a_holder_recurses_through_an_ever_larger_generic_type_then_planning_ends()
        {
            // Holder<int> held a Holder<List<int>>, which held a Holder<List<List<int>>>: each a new type, so the guard
            // against a type already on the path never fired and planning overflowed the stack.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class Holder<T>
                         {
                             public Holder<System.Collections.Generic.List<T>> Next { get; set; }

                             public ChildResource Child { get; set; }
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public Holder<int> Holder { get; set; }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal))
                .Should().Contain("\"Holder.Child\"");
        }

        [Fact]
        public void When_a_generic_holder_is_nested_in_itself_finitely_then_each_level_is_walked()
        {
            // The guard against ever larger constructions used to stop at any second construction of Holder<T>, so the
            // finite Holder<Holder<ChildResource>> was taken to hold nothing.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class Holder<T>
                         {
                             public T Value { get; set; }
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public Holder<Holder<ChildResource>> Wrapped { get; set; }
                         }
                         """;

            var generated = Compile(source).Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal));

            generated.Should().Contain("\"Wrapped.Value.Value\"");
        }

        [Fact]
        public void When_a_class_nested_in_a_generic_type_holds_a_larger_construction_of_itself_then_the_walk_ends()
        {
            // Outer<T>.Holder is generic only through Outer<T>, so it has no type arguments of its own, and measuring its
            // nesting from them threw.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class Outer<T>
                         {
                             public class Holder
                             {
                                 public ChildResource Child { get; set; }

                                 public Outer<System.Collections.Generic.List<T>>.Holder Next { get; set; }
                             }
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public Outer<int>.Holder Held { get; set; }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Should().NotContain(static d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
            result.Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal))
                .Should().Contain("\"Held.Child\"");
        }

        [Theory]
        [InlineData("internal")]
        [InlineData("private protected")]
        public void When_an_inherited_included_property_cannot_be_read_from_another_assembly_then_it_is_not_walked(string accessibility)
        {
            // Whether the walk could read an inherited getter through this was decided as if the resource declared it, so a
            // getter only the base's assembly can reach was read, and the generated code did not compile.
            var contract = TestHelpers.CreateReferenceFromSource(
                $$"""
                  using Blueprint.Model;

                  namespace Contract;

                  public class ContractChildResource : ApiResource
                  {
                  }

                  public class ContractBaseResource : ApiResource
                  {
                      [System.Text.Json.Serialization.JsonInclude]
                      {{accessibility}} ContractChildResource Inherited { get; set; }
                  }
                  """,
                "Contract");
            var source = """
                         using Blueprint.Model;

                         namespace TestNamespace;

                         public partial class ParentResource : Contract.ContractBaseResource
                         {
                             public Contract.ContractChildResource Own { get; set; }
                         }
                         """;

            var result = TestHelpers.Compile<ApiResourceSourceGenerator>(source, [contract]);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            var generated = result.Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal));
            generated.Should().Contain("\"Own\"").And.NotContain("Inherited");
        }

        [Theory]
        [InlineData("public partial class Recursive : ListApiResource<System.Collections.Generic.List<Recursive>> { public Recursive() : base([]) { } }")]
        [InlineData("public partial class Growing<T> : ListApiResource<Growing<System.Collections.Generic.List<T>>> { public Growing() : base([]) { } }")]
        public void When_a_resource_collection_holds_itself_then_planning_ends(string resource)
        {
            // Planning a resource collection's items entered the same resource collection again (through a list of itself,
            // or a larger construction of itself each time), and the generator overflowed its stack.
            // Nothing need be generated for these empty collections, so there is no output whose caching to check.
            var result = Compile(resource, assertCacheability: false);

            result.Diagnostics.Should().NotContain(static d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
        }

        [Fact]
        public void When_an_interface_inherits_two_properties_of_one_name_then_each_is_read_through_its_own_interface()
        {
            // Both were read as holder.Child, which is ambiguous between the two interfaces, and the walk did not compile.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public interface IFirst
                         {
                             [System.Text.Json.Serialization.JsonPropertyName("first")]
                             ChildResource Child { get; }
                         }

                         public interface ISecond
                         {
                             [System.Text.Json.Serialization.JsonPropertyName("second")]
                             ChildResource Child { get; }
                         }

                         public interface ICombined : IFirst, ISecond
                         {
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public ICombined Combined { get; set; }
                         }
                         """;

            var result = Compile(source);
            var generated = result.Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal));

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            generated.Should().Contain("((global::TestNamespace.IFirst)").And.Contain("((global::TestNamespace.ISecond)");
        }

        [Fact]
        public void When_a_base_resource_seals_its_walk_then_a_derived_resource_keeps_it()
        {
            // Only the resource's own WalkChildren was looked for, so a derived resource had an override generated over its
            // base's sealed one, which did not compile (CS0239).
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class BaseResource : ApiResource
                         {
                             public ChildResource Child { get; set; }

                             public sealed override void WalkChildren(ResourceWalker walker)
                             {
                                 walker.WalkProperty(this.Child, "Child");
                             }
                         }

                         public partial class ParentResource : BaseResource
                         {
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Select(static tree => tree.ToString()).Should().NotContain(static text => text.Contains("WalkChildren", StringComparison.Ordinal));
        }

        [Fact]
        public void When_an_included_protected_property_is_hidden_then_it_is_read_through_base()
        {
            // The hidden getter was read through a cast to the base, which C# rejects for a protected member (CS1540).
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class BaseResource : ApiResource
                         {
                             [System.Text.Json.Serialization.JsonInclude]
                             protected ChildResource Child { get; set; }
                         }

                         public partial class ParentResource : BaseResource
                         {
                             private new string Child { get; set; }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Select(static tree => tree.ToString())
                .Should().Contain(static text => text.Contains("ParentResource", StringComparison.Ordinal) && text.Contains("base.Child", StringComparison.Ordinal));
        }

        [Fact]
        public void When_a_property_is_hidden_then_each_one_the_serializer_writes_is_walked()
        {
            // Properties were told apart by CLR name, so a base property renamed apart from the one hiding it went unwalked,
            // and a private property hiding a public one took the public one's place.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class Holder
                         {
                             [System.Text.Json.Serialization.JsonPropertyName("first")]
                             public ChildResource Child { get; set; }
                         }

                         public class RenamedHolder : Holder
                         {
                             [System.Text.Json.Serialization.JsonPropertyName("second")]
                             public new ChildResource Child { get; set; }
                         }

                         public class PrivatelyHidingHolder : Holder
                         {
                             private new string Child { get; set; }
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public RenamedHolder Renamed { get; set; }

                             public PrivatelyHidingHolder Hiding { get; set; }
                         }
                         """;

            var result = Compile(source);
            var generated = result.Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal));

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            generated.Split("\"Renamed.Child\"").Length.Should().Be(3, "both the derived and the base Child are written");
            generated.Should().Contain("((global::TestNamespace.Holder)").And.Contain("\"Hiding.Child\"");
        }

        [Theory]
        [InlineData("public override string Object => \"parent\";")]
        [InlineData("")]
        public void When_split_across_partial_declarations_with_base_lists_then_generates_once(string objectOverride)
        {
            // Each declaration with a base list was transformed, so both added the same sources and generation failed.
            var source = $$"""
                           public interface IMarker
                           {
                           }

                           public partial class ChildResource : ApiResource
                           {
                           }

                           public partial class ParentResource : ApiResource
                           {
                               {{objectOverride}}

                               public ChildResource Child { get; set; }
                           }

                           public partial class ParentResource : IMarker
                           {
                           }
                           """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Count(static tree => tree.ToString().Contains("WalkChildren", StringComparison.Ordinal)).Should().Be(1);
        }

        [Fact]
        public void When_a_holder_is_reached_through_a_recursive_holder_first_then_its_resources_are_still_walked()
        {
            // Classifying Next while Holder was still being classified took Holder to hold nothing, and that was remembered:
            // Second's walk then left out the child Second.Holder.Child holds.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public class Holder
                         {
                             public Linked Next { get; set; }

                             public ChildResource Child { get; set; }
                         }

                         public class Linked
                         {
                             public Holder Holder { get; set; }
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public Holder First { get; set; }

                             public Linked Second { get; set; }
                         }
                         """;

            var generated = Compile(source).Output.Select(static tree => tree.ToString()).Single(static text => text.Contains("WalkChildren", StringComparison.Ordinal));

            generated.Should().Contain("\"Second.Holder.Child\"");
        }

        [Fact]
        public void When_overrides_WalkChildren_then_does_not_generate_it()
        {
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public ChildResource Child { get; set; }

                             public override void WalkChildren(ResourceWalker walker)
                             {
                             }
                         }
                         """;

            var result = Compile(source);

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
            result.Output.Select(static tree => tree.ToString()).Should().NotContain(
                static text => text.Contains("WalkChildren", StringComparison.Ordinal),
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

            var result = Compile(source);

            result.Diagnostics.Should().ContainSingle(static d => d.Id == "BP014")
                .Which.Severity.Should().Be(Microsoft.CodeAnalysis.DiagnosticSeverity.Error, "a resource written with unchecked links fails the build");

            await result.VerifyCompilationFailedAsync(SnapshotsFolder);
        }

        [Fact]
        public async Task When_a_property_is_a_deferred_sequence_of_resources_then_reports_diagnostic()
        {
            // Linking a sequence built again on each enumeration would link resources the serializer never writes.
            var source = """
                         public partial class ChildResource : ApiResource
                         {
                         }

                         public partial class ParentResource : ApiResource
                         {
                             public System.Collections.Generic.IEnumerable<ChildResource> Children { get; set; }
                         }
                         """;

            await Compile(source)
                .VerifyCompilationFailedAsync(SnapshotsFolder);
        }

        public static TheoryData<string, string> DeferredSequences => new()
        {
            { "System.Collections.Generic.IEnumerable<ChildResource>", "Items" },
            { "System.Linq.IQueryable<ChildResource>", "Items" },
            { "System.Linq.IOrderedEnumerable<ChildResource>", "Items" },
            { "System.Collections.Generic.IAsyncEnumerable<ChildResource>", "Items" },
            { "System.Collections.Generic.IEnumerable<object>", "Items" },
            { "System.Collections.Generic.IEnumerable<IShape>", "Items" },
            { "System.Collections.Generic.IEnumerable<TItem>", "Items" },
            { "System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, ChildResource>>", "Items" },
            { "System.Collections.Generic.IEnumerable<Holder>", "Items" },
            { "LazyHolder", "Items.Lines" },
            { "System.Collections.Generic.List<LazyHolder>", "Items.Lines" },
            { "AsyncHolder", "Items.Lines" },
            { "System.Collections.Generic.List<System.Collections.Generic.IEnumerable<ChildResource>>", "Items" },
        };

        [Theory]
        [MemberData(nameof(DeferredSequences))]
        public void When_a_property_is_a_deferred_sequence_that_may_hold_a_resource_then_reports_an_error(string declaredType, string path)
        {
            var result = Compile(SequenceSource(declaredType));

            var diagnostic = result.Diagnostics.Should().ContainSingle(static d => d.Id == "BP015").Which;

            diagnostic.Severity.Should().Be(Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
            diagnostic.GetMessage().Should().Contain($"'{path}'").And.Contain("IReadOnlyList<T>").And.Contain(".ToList()");
        }

        public static TheoryData<string> MaterialisedOrResourceFreeSequences =>
        [
            "System.Collections.Generic.List<ChildResource>",
            "System.Collections.Generic.IReadOnlyList<ChildResource>",
            "System.Collections.Generic.IList<ChildResource>",
            "System.Collections.Generic.ICollection<ChildResource>",
            "System.Collections.Generic.IReadOnlyCollection<ChildResource>",
            "System.Collections.Generic.HashSet<ChildResource>",
            "ChildResource[]",
            "System.Collections.Generic.Dictionary<string, ChildResource>",
            "System.Collections.Generic.IReadOnlyDictionary<string, ChildResource>",
            "System.Collections.Immutable.ImmutableArray<ChildResource>",
            "System.Collections.Generic.IEnumerable<string>",
            "System.Collections.Generic.IEnumerable<int>",
            "System.Collections.Generic.IAsyncEnumerable<string>",
            "[System.Text.Json.Serialization.JsonIgnore] System.Collections.Generic.IEnumerable<ChildResource>",
        ];

        [Theory]
        [MemberData(nameof(MaterialisedOrResourceFreeSequences))]
        public void When_a_property_is_materialised_or_cannot_hold_a_resource_then_reports_no_error(string declaredType)
        {
            var result = Compile(SequenceSource(declaredType));

            result.Diagnostics.Where(static d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
        }

        private static string SequenceSource(string declaredType)
        {
            // An attribute, when given, goes before the type, so "[JsonIgnore] IEnumerable<T>" reads as one argument.
            var (attribute, type) = declaredType.StartsWith('[')
                ? (declaredType[..(declaredType.IndexOf(']') + 1)], declaredType[(declaredType.IndexOf(']') + 2)..])
                : (string.Empty, declaredType);

            return $$"""
                     public interface IShape
                     {
                     }

                     public partial class ChildResource : ApiResource, IShape
                     {
                     }

                     public class Holder
                     {
                         public ChildResource? Child { get; set; }
                     }

                     public class LazyHolder
                     {
                         public System.Collections.Generic.IEnumerable<ChildResource> Lines { get; set; }
                     }

                     public class AsyncHolder
                     {
                         public System.Collections.Generic.IAsyncEnumerable<ChildResource> Lines { get; set; }
                     }

                     public partial class ParentResource<TItem> : ApiResource
                         where TItem : class
                     {
                         {{attribute}}
                         public {{type}} Items { get; set; }
                     }
                     """;
        }

        private static GenerationResult Compile(string source, bool assertCacheability = true)
        {
            return TestHelpers.Compile<ApiResourceSourceGenerator>("using Blueprint.Model;\n\nnamespace TestNamespace;\n\n" + source, assertCacheability);
        }
    }
}
