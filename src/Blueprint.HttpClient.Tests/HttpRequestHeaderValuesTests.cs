using System.Net.Http.Headers;
using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Model;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// How a generated headers builder adds a header or cookie property to a request: whichever of the request's or the
/// content's headers the name belongs to, and without a second cookie of a name the request already has.
/// </summary>
public sealed class HttpRequestHeaderValuesTests
{
    [Fact]
    public void A_content_header_property_is_added_to_the_content()
    {
        // Checking for it among the request headers used to throw, as Content-Language is a content header.
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/") { Content = new StringContent("{}") };

        HttpRequestHeaderValues.AddHeader(request, "Content-Language", "fr-FR");

        request.Content.Headers.ContentLanguage.Should().Equal("fr-FR");
        request.Headers.NonValidated.Contains("Content-Language").Should().BeFalse();
    }

    [Fact]
    public void A_request_header_property_is_added_to_a_request_with_content()
    {
        // Checking for it among the content headers used to throw, as Accept is a request header.
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/") { Content = new StringContent("{}") };

        HttpRequestHeaderValues.AddHeader(request, "Accept", "application/json");

        request.Headers.Accept.Should().Equal(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    [Fact]
    public void A_content_header_the_request_already_has_is_kept()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/") { Content = new StringContent("{}") };
        request.Content.Headers.ContentLanguage.Add("en-GB");

        HttpRequestHeaderValues.AddHeader(request, "Content-Language", "fr-FR");

        request.Content.Headers.ContentLanguage.Should().Equal("en-GB");
    }

    [Theory]
    [InlineData("corr\r\nX-Injected: 1")]
    [InlineData("corr\nX-Injected: 1")]
    [InlineData("corr\rX")]
    [InlineData("corr\0")]
    public void A_header_value_with_a_line_break_or_NUL_is_refused_and_not_added(string value)
    {
        // TryAddWithoutValidation does not check a value, so one with a line break could have added a header of its own.
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/") { Content = new StringContent("{}") };

        var add = () => HttpRequestHeaderValues.AddHeader(request, "X-Correlation-Id", value);

        add.Should().Throw<ArgumentException>().WithMessage("*X-Correlation-Id*");
        request.Headers.NonValidated.Contains("X-Correlation-Id").Should().BeFalse();
        request.Headers.NonValidated.Contains("X-Injected").Should().BeFalse();
    }

    [Fact]
    public void A_cookie_the_request_has_under_a_differently_cased_name_is_kept_and_not_sent_twice()
    {
        // The host's cookie collection compares names case-insensitively, so PREF-LOCALE and pref-locale are one cookie.
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost/");
        request.Headers.TryAddWithoutValidation("Cookie", "PREF-LOCALE=fr-FR");

        HttpRequestHeaderValues.AddCookie(request, "pref-locale", "en-GB");

        request.Headers.GetValues("Cookie").Should().Equal("PREF-LOCALE=fr-FR");
    }

    [Theory]
    [InlineData("key-1", "key-1")]
    [InlineData("\"key-1\"", "key-1")]
    [InlineData("\"\\\"quoted\\\"\"", "\"\\\"quoted\\\"\"")]
    public void An_IdempotencyKey_is_sent_as_a_header_the_host_reads_back_as_the_same_key(string parsed, string sent)
    {
        // #250: a key whose value itself starts and ends with a quote is sent quoted, or the host would read it unquoted.
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/");
        IdempotencyKey? key = IdempotencyKey.Parse(parsed);

        HttpRequestHeaderValues.AddHeader(request, "Idempotency-Key", key);

        request.Headers.NonValidated["Idempotency-Key"].ToString().Should().Be(sent);
    }

    [Fact]
    public void No_IdempotencyKey_sends_no_header()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/");

        HttpRequestHeaderValues.AddHeader(request, "Idempotency-Key", (IdempotencyKey?)null);

        request.Headers.NonValidated.Contains("Idempotency-Key").Should().BeFalse();
    }
}
