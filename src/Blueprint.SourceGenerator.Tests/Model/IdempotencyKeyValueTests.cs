using System.Text.Json;
using AwesomeAssertions;
using Blueprint.Idempotency;

namespace Blueprint.SourceGenerator.Tests.Model;

/// <summary>
/// Issue #250: an <see cref="IdempotencyKey"/> exists only once its value has passed the key's rules: 1 to 255 characters
/// of visible ASCII and space, not only spaces, a key sent as the IETF draft's quoted string read as its value.
/// </summary>
public class IdempotencyKeyValueTests
{
    [Theory]
    [InlineData("key-1", "key-1")]
    [InlineData("a", "a")]
    [InlineData("order 42 / retry", "order 42 / retry")]
    [InlineData("\"key-1\"", "key-1")]
    [InlineData("\"say \\\"hi\\\" \\\\ bye\"", "say \"hi\" \\ bye")]
    [InlineData("\"half", "\"half")]
    public void A_valid_key_parses_to_its_value_with_a_quoted_key_unquoted(string sent, string expected)
    {
        IdempotencyKey.TryParse(sent, out var key).Should().BeTrue();
        key.Value.Should().Be(expected);
        IdempotencyKey.Parse(sent).Should().Be(key);
        key.ToString().Should().Be(expected);
    }

    [Fact]
    public void A_key_of_255_characters_parses_and_one_of_256_does_not()
    {
        IdempotencyKey.TryParse(new string('k', 255), out _).Should().BeTrue();
        IdempotencyKey.TryParse(new string('k', 256), out _).Should().BeFalse();

        // The bound applies to the value, so a quoted key may be two characters longer as sent.
        IdempotencyKey.TryParse("\"" + new string('k', 255) + "\"", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\"\"")]
    [InlineData("   ")]
    [InlineData("\" \"")]
    [InlineData("tab\tinside")]
    [InlineData("line\nbreak")]
    [InlineData("café")]
    [InlineData("nul\0")]
    public void An_invalid_key_does_not_parse(string? sent)
    {
        IdempotencyKey.TryParse(sent, out var key).Should().BeFalse();
        key.Should().Be(default(IdempotencyKey));

        var parse = () => IdempotencyKey.Parse(sent!);
        parse.Should().Throw<Exception>().Which.Should().Match<Exception>(static e => e is FormatException || e is ArgumentNullException);
    }

    [Fact]
    public void The_failure_says_why_the_key_was_refused()
    {
        var parse = () => IdempotencyKey.Parse(new string('k', 256));

        parse.Should().Throw<FormatException>().WithMessage("*256 characters*at most 255*");
    }

    [Fact]
    public void Keys_are_equal_when_their_values_are_equal_ordinally()
    {
        var bare = IdempotencyKey.Parse("Key-1");
        var quoted = IdempotencyKey.Parse("\"Key-1\"");
        var other = IdempotencyKey.Parse("key-1");

        (bare == quoted).Should().BeTrue();
        bare.GetHashCode().Should().Be(quoted.GetHashCode());
        (bare != other).Should().BeTrue("a key is compared ordinally, as the store compares it");
    }

    [Fact]
    public void A_default_key_has_no_value_to_read()
    {
        var read = () => default(IdempotencyKey).Value;

        read.Should().Throw<InvalidOperationException>();
        default(IdempotencyKey).ToString().Should().BeEmpty();
    }

    [Theory]
    [InlineData("key-1", "key-1")]
    [InlineData("\"key-1\"", "key-1")]
    [InlineData("\"\\\"quoted\\\"\"", "\"\\\"quoted\\\"\"")]
    [InlineData("\" key \"", "\" key \"")]
    [InlineData("\" key\"", "\" key\"")]
    [InlineData("\"key \"", "\"key \"")]
    public void A_key_is_written_as_a_header_its_parse_reads_back(string sent, string header)
    {
        var key = IdempotencyKey.Parse(sent);

        key.ToHeaderValue().Should().Be(header);
        IdempotencyKey.Parse(key.ToHeaderValue()).Should().Be(key);
    }

    [Fact]
    public void A_key_round_trips_through_json_as_a_plain_string()
    {
        var holder = new KeyHolder { Key = IdempotencyKey.Parse("key-1") };

        var json = JsonSerializer.Serialize(holder);

        json.Should().Be("""{"Key":"key-1"}""");
        JsonSerializer.Deserialize<KeyHolder>(json)!.Key.Should().Be(holder.Key);
        JsonSerializer.Deserialize<KeyHolder>("""{"Key":null}""")!.Key.Should().BeNull();
    }

    [Theory]
    [InlineData("\"\\\"quoted\\\"\"", "\"quoted\"")]
    [InlineData("\"\\\"\\\"\"", "\"\"")]
    [InlineData("\"\\\" \\\"\"", "\" \"")]
    public void A_key_whose_value_is_quoted_round_trips_through_json_unchanged(string header, string value)
    {
        // JSON holds the value itself, so a value with its own quotes is read as it was written, not unquoted again.
        var holder = new KeyHolder { Key = IdempotencyKey.Parse(header) };

        var read = JsonSerializer.Deserialize<KeyHolder>(JsonSerializer.Serialize(holder))!;

        read.Key!.Value.Value.Should().Be(value);
    }

    [Theory]
    [InlineData("""{"Key":""}""")]
    [InlineData("""{"Key":"   "}""")]
    [InlineData("""{"Key":42}""")]
    public void An_invalid_key_is_refused_when_json_is_read(string json)
    {
        var read = () => JsonSerializer.Deserialize<KeyHolder>(json);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_key_over_255_characters_is_refused_when_json_is_read()
    {
        var read = () => JsonSerializer.Deserialize<KeyHolder>($$"""{"Key":"{{new string('k', 256)}}"}""");

        read.Should().Throw<JsonException>().WithMessage("*at most 255*");
    }

    private sealed class KeyHolder
    {
        public IdempotencyKey? Key { get; set; }
    }
}
