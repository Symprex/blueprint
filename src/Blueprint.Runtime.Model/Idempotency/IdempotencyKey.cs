using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Blueprint.Idempotency;

/// <summary>
/// A client's idempotency key (ADR 0003): 1 to <see cref="MaxLength"/> characters of visible ASCII and space, not only
/// spaces. It is made only by <see cref="Parse(string)"/> and <see cref="TryParse(string?, out IdempotencyKey)"/>, which
/// check those rules, so a key that breaks them cannot exist as an <see cref="IdempotencyKey"/>.
/// </summary>
/// <remarks>
/// <para>
/// An operation declares one as an <c>IdempotencyKey?</c> property marked <see cref="IdempotencyKeyAttribute"/>, as it
/// can declare a <see cref="string"/> one. The property is bound from the <c>Idempotency-Key</c> header, and a header that
/// is not a key is answered with the <c>idempotency_key_invalid</c> 400, as a <see cref="string"/> key's is. Its OpenAPI
/// schema is a string with the key's length bounds and <see cref="Pattern"/>, whatever the document's schema naming.
/// </para>
/// <para>
/// The header is draft-ietf-httpapi-idempotency-key-header's Structured Field String, whose characters are those above. A
/// key sent quoted, with <c>\"</c> and <c>\\</c> escapes, is read as its value, so it is the same key as the value sent
/// bare; the length bound applies to the value. <see cref="ToHeaderValue"/> writes a key back as a header its parse
/// reads as the same key.
/// </para>
/// <para>
/// It is written to JSON as its value, a plain string, and a string read from JSON is that value, checked as a header is
/// but not unquoted: one that is not a key fails the read. <c>default(IdempotencyKey)</c> is the one value not made by a parse; it has no
/// <see cref="Value"/>, and an operation declares its key nullable so that a request with none is <see langword="null"/>.
/// </para>
/// <para>
/// A <see cref="string"/> key keeps the rules it had before this type: the same lengths and the refusal of a key of only
/// whitespace, but any characters. The two share the one check, <see cref="Check"/>.
/// </para>
/// </remarks>
[PublicAPI]
[JsonConverter(typeof(IdempotencyKeyJsonConverter))]
public readonly struct IdempotencyKey : IEquatable<IdempotencyKey>, IParsable<IdempotencyKey>
{
    /// <summary>
    /// The most characters a key's value may have.
    /// </summary>
    public const int MaxLength = 255;

    /// <summary>
    /// The ECMA-262 pattern a key's header value matches, as its OpenAPI schema writes it: visible ASCII and space
    /// (<c>%x20-7E</c>, a Structured Field String's characters, its quotes included), with at least one character that is
    /// not a space.
    /// </summary>
    public const string Pattern = "^[ -~]*[!-~][ -~]*$";

    private readonly string? _value;

    private IdempotencyKey(string value)
    {
        this._value = value;
    }

    /// <summary>
    /// Gets the key's value, unquoted.
    /// </summary>
    /// <exception cref="InvalidOperationException">The key is <c>default(IdempotencyKey)</c>, which has no value.</exception>
    public string Value => this._value ?? throw new InvalidOperationException(
        "This IdempotencyKey is default(IdempotencyKey), which no parse made and which has no value. Declare an optional key as IdempotencyKey?, so a request without one is null.");

    /// <summary>
    /// Returns whether two keys have the same value, compared ordinally, as the store compares them.
    /// </summary>
    /// <param name="left">A key.</param>
    /// <param name="right">Another key.</param>
    /// <returns>Whether they are the same key.</returns>
    public static bool operator ==(IdempotencyKey left, IdempotencyKey right)
    {
        return left.Equals(right);
    }

    /// <summary>
    /// Returns whether two keys have different values, compared ordinally.
    /// </summary>
    /// <param name="left">A key.</param>
    /// <param name="right">Another key.</param>
    /// <returns>Whether they are different keys.</returns>
    public static bool operator !=(IdempotencyKey left, IdempotencyKey right)
    {
        return !left.Equals(right);
    }

    /// <summary>
    /// Parses a key as it is sent, bare or quoted.
    /// </summary>
    /// <param name="s">The key as it was sent.</param>
    /// <returns>The key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="s"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException"><paramref name="s"/> is not a key; the message says why.</exception>
    public static IdempotencyKey Parse(string s)
    {
        ArgumentNullException.ThrowIfNull(s);

        return Parse(s, out var result, out var value) is { } fault
            ? throw new FormatException(Describe(fault, value))
            : result;
    }

    /// <inheritdoc cref="Parse(string)" />
    /// <param name="s">The key as it was sent.</param>
    /// <param name="provider">Unused: a key is not culture-sensitive.</param>
    public static IdempotencyKey Parse(string s, IFormatProvider? provider)
    {
        return Parse(s);
    }

    /// <summary>
    /// Parses a key as it is sent, bare or quoted, or returns <see langword="false"/> when it is not one.
    /// </summary>
    /// <param name="s">The key as it was sent.</param>
    /// <param name="result">The key, or <c>default(IdempotencyKey)</c> when it is not one.</param>
    /// <returns>Whether <paramref name="s"/> is a key.</returns>
    public static bool TryParse([NotNullWhen(true)] string? s, out IdempotencyKey result)
    {
        return Parse(s, out result, out _) is null;
    }

    /// <inheritdoc cref="TryParse(string?, out IdempotencyKey)" />
    /// <param name="s">The key as it was sent.</param>
    /// <param name="provider">Unused: a key is not culture-sensitive.</param>
    /// <param name="result">The key, or <c>default(IdempotencyKey)</c> when it is not one.</param>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out IdempotencyKey result)
    {
        return TryParse(s, out result);
    }

    /// <summary>
    /// Writes the key as an <c>Idempotency-Key</c> header value that <see cref="Parse(string)"/> reads back as this key:
    /// its value bare, unless the value itself starts and ends with a quote, when it would be read as a quoted key, or
    /// starts or ends with a space, which HTTP drops from a header value; either is written quoted instead.
    /// </summary>
    /// <returns>The header value.</returns>
    public string ToHeaderValue()
    {
        var value = this.Value;

        var readAsQuoted = value.Length >= 2 && value[0] == '"' && value[^1] == '"';
        if (!readAsQuoted && value[0] != ' ' && value[^1] != ' ')
        {
            return value;
        }

        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <inheritdoc />
    public bool Equals(IdempotencyKey other)
    {
        return string.Equals(this._value, other._value, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is IdempotencyKey other && this.Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return this._value is null ? 0 : StringComparer.Ordinal.GetHashCode(this._value);
    }

    /// <summary>
    /// Returns the key's value, or an empty string for <c>default(IdempotencyKey)</c>.
    /// </summary>
    /// <returns>The value.</returns>
    public override string ToString()
    {
        return this._value ?? string.Empty;
    }

    /// <summary>
    /// The one check of a key's value, already unquoted, that an <see cref="IdempotencyKey"/> and a <see cref="string"/>
    /// key share: what is wrong with it, or <see langword="null"/> when it is a key. The faults are found in the order
    /// they are listed, so a <see cref="string"/> key, which allows any characters, can pass
    /// <see cref="IdempotencyKeyFault.DisallowedCharacter"/> knowing nothing else is wrong.
    /// </summary>
    /// <param name="value">The value, unquoted; <see langword="null"/> or empty is no key.</param>
    /// <returns>The fault, or <see langword="null"/>.</returns>
    internal static IdempotencyKeyFault? Check(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return IdempotencyKeyFault.Missing;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return IdempotencyKeyFault.Whitespace;
        }

        if (value.Length > MaxLength)
        {
            return IdempotencyKeyFault.TooLong;
        }

        foreach (var c in value)
        {
            if (c is < ' ' or > '~')
            {
                return IdempotencyKeyFault.DisallowedCharacter;
            }
        }

        return null;
    }

    /// <summary>
    /// Parses a key as it is sent, bare or quoted, returning what is wrong with it instead of throwing, for a caller that
    /// answers each fault its own way.
    /// </summary>
    /// <param name="s">The key as it was sent.</param>
    /// <param name="result">The key, or <c>default(IdempotencyKey)</c> when it is not one.</param>
    /// <param name="value">The value, unquoted, whether or not it is a key.</param>
    /// <returns>The fault, or <see langword="null"/> when <paramref name="s"/> is a key.</returns>
    internal static IdempotencyKeyFault? Parse(string? s, out IdempotencyKey result, out string? value)
    {
        value = Unquote(s);

        if (Check(value) is { } fault)
        {
            result = default;
            return fault;
        }

        result = new IdempotencyKey(value!);
        return null;
    }

    /// <summary>
    /// Makes a key from its value as it is, not unquoted, as JSON holds it, returning what is wrong with it instead of
    /// throwing.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="result">The key, or <c>default(IdempotencyKey)</c> when it is not one.</param>
    /// <returns>The fault, or <see langword="null"/> when <paramref name="value"/> is a key.</returns>
    internal static IdempotencyKeyFault? FromValue(string? value, out IdempotencyKey result)
    {
        if (Check(value) is { } fault)
        {
            result = default;
            return fault;
        }

        result = new IdempotencyKey(value!);
        return null;
    }

    /// <summary>
    /// Says what is wrong with a key's value, for a refusal's message.
    /// </summary>
    /// <param name="fault">What <see cref="Check"/> found.</param>
    /// <param name="value">The value, unquoted.</param>
    /// <returns>The description.</returns>
    internal static string Describe(IdempotencyKeyFault fault, string? value)
    {
        return fault switch
        {
            IdempotencyKeyFault.Missing => "An idempotency key needs at least one character, and none was sent.",
            IdempotencyKeyFault.Whitespace => "An idempotency key of only whitespace was sent.",
            IdempotencyKeyFault.TooLong => $"The idempotency key is {value?.Length} characters long, and may be at most {MaxLength}.",
            _ => "The idempotency key has a character other than visible ASCII and space, which a key may not have.",
        };
    }

    /// <summary>
    /// Reads a key sent as draft-ietf-httpapi-idempotency-key-header's Structured Field String (RFC 9651 §3.3.3), quoted
    /// with <c>\"</c> and <c>\\</c> escapes, as its value, so that it is the same key as that value sent bare. A key that
    /// is not one quoted string is returned as it was sent.
    /// </summary>
    /// <param name="key">The key as it was sent.</param>
    /// <returns>The key.</returns>
    internal static string? Unquote(string? key)
    {
        if (key is not { Length: >= 2 } || key[0] != '"' || key[^1] != '"')
        {
            return key;
        }

        var value = new StringBuilder(key.Length - 2);
        for (var i = 1; i < key.Length - 1; i++)
        {
            var c = key[i];
            if (c == '\\')
            {
                // Only \" and \\ are escapes; anything else, or a closing quote inside the value, is not one string.
                if (i + 1 >= key.Length - 1 || key[i + 1] is not ('"' or '\\'))
                {
                    return key;
                }

                value.Append(key[++i]);
            }
            else if (c == '"')
            {
                return key;
            }
            else
            {
                value.Append(c);
            }
        }

        return value.ToString();
    }
}

/// <summary>
/// What is wrong with an idempotency key's value, as <see cref="IdempotencyKey.Check"/> finds it.
/// </summary>
internal enum IdempotencyKeyFault
{
    /// <summary>No key: <see langword="null"/> or empty.</summary>
    Missing,

    /// <summary>A key of only whitespace.</summary>
    Whitespace,

    /// <summary>A key over <see cref="IdempotencyKey.MaxLength"/> characters.</summary>
    TooLong,

    /// <summary>A key with a character outside visible ASCII and space, which only a <see cref="string"/> key may have.</summary>
    DisallowedCharacter,
}

/// <summary>
/// Writes an <see cref="IdempotencyKey"/> to JSON as its value, a plain string, and reads one back as that value, checked
/// as <see cref="IdempotencyKey.TryParse(string?, out IdempotencyKey)"/> checks one but not unquoted, so a string that is
/// not a key fails the read and a value with its own quotes reads back unchanged.
/// </summary>
/// <remarks>
/// Public so that the serializer contexts the source generator writes for an app can name it, as they name any converter
/// a type declares. A <see langword="null"/> of an <c>IdempotencyKey?</c> is read and written by the serializer itself.
/// </remarks>
[PublicAPI]
public sealed class IdempotencyKeyJsonConverter : JsonConverter<IdempotencyKey>
{
    /// <inheritdoc />
    public override IdempotencyKey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"An idempotency key is a JSON string, not a {reader.TokenType}.");
        }

        // JSON holds the value itself, as Write writes it, so it is checked as it is and not unquoted as a header is.
        var value = reader.GetString();

        return IdempotencyKey.FromValue(value, out var key) is { } fault
            ? throw new JsonException(IdempotencyKey.Describe(fault, value))
            : key;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, IdempotencyKey value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStringValue(value.Value);
    }
}
