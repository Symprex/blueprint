using System.Net;
using AwesomeAssertions;
using Blueprint.Model;
using Blueprint.Model.Attributes;

namespace Blueprint.HttpClient.Tests;

/// <summary>
/// A request <see cref="BlueprintHttpClient.CreateRequest{TOperation}"/> could not finish building is disposed before the
/// failure reaches the caller, who never receives it to dispose of: its content, a stream or a multipart form the operation
/// built, would otherwise be left open.
/// </summary>
public sealed class CreateRequestDisposalTests
{
    [Fact]
    public void A_request_whose_header_property_is_refused_is_disposed_with_its_streamed_body()
    {
        var body = new TrackedStream();
        var client = new BlueprintHttpClient(new System.Net.Http.HttpClient(new FakeHttpHandler(static _ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            BaseAddress = new Uri("https://localhost/api/"),
        });

        var create = () => client.CreateRequest(HttpMethod.Post, "/notes/upload", new UploadNoteCommand { Content = body, Trace = "trace\r\nX-Injected: 1" });

        create.Should().Throw<ArgumentException>().WithMessage("*X-Trace*");
        body.Disposed.Should().BeTrue("the request that owned it was never handed to the caller");
    }

    private sealed class TrackedStream : MemoryStream
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            this.Disposed = true;
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Uploads a note as the request's whole body, with a trace id as a header. Built, never sent, by
/// <see cref="CreateRequestDisposalTests"/>.
/// </summary>
[RootLink("/notes/upload")]
[HttpPost]
[AllowAnonymous]
public partial class UploadNoteCommand : ICommand<string>
{
    /// <summary>Gets or sets the note, sent as the body.</summary>
    public Stream? Content { get; set; }

    /// <summary>Gets or sets the trace id, sent as a header.</summary>
    [FromHeader("X-Trace")]
    public string? Trace { get; set; }
}
