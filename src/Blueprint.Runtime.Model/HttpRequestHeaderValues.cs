namespace Blueprint.Model;

/// <summary>
/// The pieces a generated <see cref="IHttpRequestHeadersBuilder"/> adds an operation's header and cookie properties to a
/// request with, so each operation's implementation is only the list of its own properties.
/// </summary>
/// <remarks>
/// <para>
/// The source generator calls these; they are not meant to be called by hand. A value is written as the host's generated
/// binding parses it back (<c>PipelineHelpers.BindHeaderValue</c> and <c>BindCookieValue</c>), with the invariant culture,
/// as <see cref="HttpRequestBodies"/> writes a form field: a <see langword="bool"/> as <c>true</c> or <c>false</c>, an enum
/// as its name, a <see cref="DateTime"/> or <see cref="DateTimeOffset"/> in the round-trip (<c>O</c>) format.
/// </para>
/// <para>
/// A <see langword="null"/> or empty value is not sent, so the host leaves the property as it was. A header or cookie the
/// request already has is left as it is: a caller's own customisation, which runs first, wins.
/// </para>
/// </remarks>
public static class HttpRequestHeaderValues
{
    private const string CookieHeaderName = "Cookie";

    /// <summary>
    /// Adds a header-owned property's value to the request as the header the host reads it from, unless the request already
    /// has that header.
    /// </summary>
    /// <remarks>
    /// The host reads only a header's first value, so a second would be ignored; the one already there is kept instead. The
    /// value is sent as it is, not encoded, so one with a carriage return, a line feed or a NUL, which could end the header
    /// and start another, is refused. A content header, such as <c>Content-Language</c>, is added to the request's content,
    /// so on a request without a body, such as a GET, it is dropped.
    /// </remarks>
    /// <exception cref="ArgumentException">The value contains a carriage return, a line feed or a NUL.</exception>
    /// <typeparam name="T">The property's type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="name">The header's name, the property's binding name.</param>
    /// <param name="value">The property's value.</param>
    public static void AddHeader<T>(HttpRequestMessage request, string name, T? value)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(name);

        // NonValidated: Contains on the validated collection throws for a name that belongs to the other one, a content header
        // such as Content-Language among the request headers or a request header such as Accept among the content's.
        if (HttpRequestBodies.FormatField(value) is not { Length: > 0 } text
            || request.Headers.NonValidated.Contains(name)
            || request.Content?.Headers.NonValidated.Contains(name) == true)
        {
            return;
        }

        // TryAddWithoutValidation does not check the value, so a line break would reach the wire as the end of the header.
        if (text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new ArgumentException(
                $"The value for the '{name}' header contains a carriage return, a line feed or a NUL, which a header cannot carry.",
                nameof(value));
        }

        // A content header (Content-Language, say) cannot be a request header; it goes on the content, where there is one.
        // A request without a body (a GET, say) has none, so it is dropped, and the host leaves the property as it was.
        if (!request.Headers.TryAddWithoutValidation(name, text))
        {
            request.Content?.Headers.TryAddWithoutValidation(name, text);
        }
    }

    /// <summary>
    /// Adds a cookie-owned property's value to the request's one <c>Cookie</c> header, unless that header already has a
    /// cookie of the name.
    /// </summary>
    /// <remarks>
    /// The value is escaped as a URI component, which the host's cookie collection unescapes, so a space, a <c>;</c> or a
    /// <c>,</c> survives the trip. Cookies already on the request, from more than one <c>Cookie</c> header included, are
    /// kept, first, in the one header the request is left with.
    /// </remarks>
    /// <typeparam name="T">The property's type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="name">The cookie's name, the property's binding name.</param>
    /// <param name="value">The property's value.</param>
    public static void AddCookie<T>(HttpRequestMessage request, string name, T? value)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(name);

        if (HttpRequestBodies.FormatField(value) is not { Length: > 0 } text)
        {
            return;
        }

        var cookie = name + "=" + Uri.EscapeDataString(text);

        if (!request.Headers.TryGetValues(CookieHeaderName, out var existing))
        {
            request.Headers.TryAddWithoutValidation(CookieHeaderName, cookie);
            return;
        }

        var pairs = existing
            .SelectMany(static header => header.Split(';'))
            .Select(static pair => pair.Trim())
            .Where(static pair => pair.Length > 0)
            .ToList();

        if (pairs.Any(pair => IsCookieNamed(pair, name)))
        {
            return;
        }

        pairs.Add(cookie);

        request.Headers.Remove(CookieHeaderName);
        request.Headers.TryAddWithoutValidation(CookieHeaderName, string.Join("; ", pairs));
    }

    private static bool IsCookieNamed(string pair, string name)
    {
        var equals = pair.IndexOf('=', StringComparison.Ordinal);
        var pairName = equals < 0 ? pair : pair[..equals];

        // The host's cookie collection compares names without case, so PREF-LOCALE and pref-locale are one cookie there.
        return pairName.Trim().Equals(name, StringComparison.OrdinalIgnoreCase);
    }
}
