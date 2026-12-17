using AwesomeAssertions;
using Blueprint.Model;
using Blueprint.Runtime.Exec;

namespace Blueprint.SourceGenerator.Tests.Integration.Exec;

/// <summary>
/// <see cref="OperationResult.Unwrap{T}"/> on <see cref="OkResult{T}"/>, <see cref="CreatedResult{T}"/> and
/// <see cref="AcceptedResult{T}"/> (Symprex/blueprint#262): a test that executes an operation in-process unwraps its result
/// to the operation's declared result, which may be the wrapper itself or a union holding it. Each used to throw
/// <see cref="InvalidCastException"/>, because the wrappers only ever unwrapped to their content.
/// </summary>
public class ContentResultUnwrapTests
{
    public static TheoryData<OperationResult> Wrappers => new()
    {
        new OkResult<Widget>(new Widget("w-1")),
        new CreatedResult<Widget>(new Widget("w-1")),
        new AcceptedResult<Widget>(new Widget("w-1")),
    };

    [Theory]
    [MemberData(nameof(Wrappers))]
    public void A_wrapper_unwraps_to_its_content(OperationResult result)
    {
        result.Unwrap<Widget>().Id.Should().Be("w-1");
    }

    [Theory]
    [MemberData(nameof(Wrappers))]
    public void A_wrapper_unwraps_to_its_content_as_object_rather_than_to_itself(OperationResult result)
    {
        result.Unwrap<object>().Should().BeOfType<Widget>();
    }

    [Fact]
    public void An_accepted_result_unwraps_to_itself()
    {
        var accepted = new AcceptedResult<Widget>(new Widget("w-1"));

        accepted.Unwrap<AcceptedResult<Widget>>().Should().BeSameAs(accepted);
    }

    [Fact]
    public void An_ok_result_unwraps_to_itself()
    {
        var ok = new OkResult<Widget>(new Widget("w-1"));

        ok.Unwrap<OkResult<Widget>>().Should().BeSameAs(ok);
    }

    [Fact]
    public void A_created_result_unwraps_to_itself()
    {
        var created = new CreatedResult<Widget>(new Widget("w-1"));

        created.Unwrap<CreatedResult<Widget>>().Should().BeSameAs(created);
    }

    [Fact]
    public void An_accepted_result_unwraps_to_a_union_holding_it()
    {
        var accepted = new AcceptedResult<Widget>(new Widget("w-1"));

        var union = accepted.Unwrap<Results<OkResult<Widget>, AcceptedResult<Widget>>>();

        union.IsT2.Should().BeTrue();
        union.AsT2.Should().BeSameAs(accepted);
    }

    [Fact]
    public void An_ok_result_unwraps_to_a_union_holding_it()
    {
        var ok = new OkResult<Widget>(new Widget("w-1"));

        var union = ok.Unwrap<Results<OkResult<Widget>, AcceptedResult<Widget>>>();

        union.IsT1.Should().BeTrue();
        union.AsT1.Should().BeSameAs(ok);
    }

    [Fact]
    public void A_created_result_unwraps_to_a_union_holding_it()
    {
        var created = new CreatedResult<Widget>(new Widget("w-1"));

        var union = created.Unwrap<Results<CreatedResult<Widget>, NotFoundResult<Widget>>>();

        union.IsT1.Should().BeTrue();
        union.AsT1.Should().BeSameAs(created);
    }

    [Fact]
    public void A_not_found_result_unwraps_to_its_content_to_itself_and_to_a_union_holding_it()
    {
        var notFound = new NotFoundResult<Widget>(new Widget("w-1"));

        notFound.Unwrap<Widget>().Id.Should().Be("w-1");
        notFound.Unwrap<NotFoundResult<Widget>>().Should().BeSameAs(notFound);
        var union = notFound.Unwrap<Results<OkResult<Widget>, NotFoundResult<Widget>>>();
        union.IsT2.Should().BeTrue();
        union.AsT2.Should().BeSameAs(notFound);
    }

    [Fact]
    public void A_conflict_result_unwraps_to_its_content_to_itself_and_to_a_union_holding_it()
    {
        var conflict = new ConflictResult<Widget>(new Widget("w-1"));

        conflict.Unwrap<Widget>().Id.Should().Be("w-1");
        conflict.Unwrap<ConflictResult<Widget>>().Should().BeSameAs(conflict);
        var union = conflict.Unwrap<Results<OkResult<Widget>, ConflictResult<Widget>>>();
        union.IsT2.Should().BeTrue();
        union.AsT2.Should().BeSameAs(conflict);
    }

    [Fact]
    public void A_wrapper_still_refuses_a_type_it_neither_is_nor_holds_with_an_invalid_cast()
    {
        var accepted = new AcceptedResult<Widget>(new Widget("w-1"));

        var act = () => accepted.Unwrap<Results<OkResult<Widget>, NotFoundResult<Widget>>>();

        act.Should().Throw<InvalidCastException>();
    }

    public sealed record Widget(string Id);
}
