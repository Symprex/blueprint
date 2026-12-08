using AwesomeAssertions;
using Blueprint.Idempotency;

namespace Blueprint.SourceGenerator.Tests.Model;

/// <summary>
/// Issue #203: an idempotency record's id is <c>{scope}/{caller}/{key}</c>, and no two scope, caller and key triples share
/// one, whatever the client puts in its key.
/// </summary>
public class IdempotencyRecordTests
{
    [Fact]
    public void The_id_is_the_scope_the_caller_and_the_key()
    {
        IdempotencyRecord.CreateId("CreateWidget", "user-1", "key-1").Should().Be("CreateWidget/user-1/key-1");
    }

    [Fact]
    public void A_slash_in_a_caller_or_key_cannot_make_two_callers_share_an_id()
    {
        // A caller id with a slash (Marten's "users/1") beside a key that starts with the rest of it would otherwise join to
        // the same id as another caller's key, and one caller would be answered with the other's result.
        var owner = IdempotencyRecord.CreateId("CreateWidget", "users/1", "key-1");
        var other = IdempotencyRecord.CreateId("CreateWidget", "users", "1/key-1");

        owner.Should().Be("CreateWidget/users%2F1/key-1");
        other.Should().Be("CreateWidget/users/1%2Fkey-1");
    }

    [Fact]
    public void A_key_that_spells_an_escaped_slash_is_not_taken_for_one()
    {
        IdempotencyRecord.CreateId("CreateWidget", "user-1", "a%2Fb").Should().Be("CreateWidget/user-1/a%252Fb");
        IdempotencyRecord.CreateId("CreateWidget", "user-1", "a/b").Should().Be("CreateWidget/user-1/a%2Fb");
    }

    [Theory]
    [InlineData("", "user-1", "key-1")]
    [InlineData("CreateWidget", "", "key-1")]
    [InlineData("CreateWidget", "user-1", "")]
    public void An_empty_scope_caller_or_key_has_no_id(string scope, string caller, string key)
    {
        var create = () => IdempotencyRecord.CreateId(scope, caller, key);

        create.Should().Throw<ArgumentException>();
    }
}
