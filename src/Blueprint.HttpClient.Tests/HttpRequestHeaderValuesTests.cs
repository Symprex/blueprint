using System.Net.Http.Headers;
using Blueprint.Model;
using FluentAssertions;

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

    [Fact]
    public void A_cookie_the_request_has_under_a_differently_cased_name_is_kept_and_not_sent_twice()
    {
        // The host's cookie collection compares names case-insensitively, so PREF-LOCALE and pref-locale are one cookie.
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost/");
        request.Headers.TryAddWithoutValidation("Cookie", "PREF-LOCALE=fr-FR");

        HttpRequestHeaderValues.AddCookie(request, "pref-locale", "en-GB");

        request.Headers.GetValues("Cookie").Should().Equal("PREF-LOCALE=fr-FR");
    }
}
