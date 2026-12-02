using System.Text;
using System.Text.Json;
using Blueprint.Runtime.Exec;
using Blueprint.Runtime.Http;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.SourceGenerator.Tests.Integration.Http;

/// <summary>
/// Proves that a response body far larger than the per-thread buffer's starting size is written exactly as it serialises,
/// with its own <c>Content-Length</c>, and that writing it does not allocate an array of its own, however its body stream
/// completes the write.
/// </summary>
/// <remarks>
/// The allocation tests compare the bytes the thread allocated across one write with the body's size, so they fail for a
/// writer that grows a fresh array chain for each response (the sum of its arrays is about twice the body) and pass for one
/// that serialises into pooled memory. Each warms the thread first, as a running server's is.
/// </remarks>
public sealed class LargeResponseBodyTests
{
    private const int LargeIdLength = 250_000;

    [Fact]
    public async Task When_a_large_ok_body_is_written_then_it_is_the_serialised_content_with_its_content_length()
    {
        var (services, context) = CreateOperationContext();
        var content = new LinkWireWidgetApiResource { Id = new string('a', LargeIdLength) + "é\"\\" };
        var expected = JsonSerializer.SerializeToUtf8Bytes(content, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        using var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = services, Response = { Body = body } };

        await new HttpOperationResultExecutor().TryExecuteAsync(http, context, new OkResult<LinkWireWidgetApiResource>(content));

        http.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        http.Response.ContentLength.Should().Be(body.Length);
        body.Length.Should().BeGreaterThan(LargeIdLength);
        Encoding.UTF8.GetString(body.ToArray()).Should().Be(Encoding.UTF8.GetString(expected));
    }

    [Fact]
    public async Task When_a_large_ok_body_write_finishes_after_an_await_then_it_is_the_serialised_content()
    {
        var (services, context) = CreateOperationContext();
        var content = new LinkWireWidgetApiResource { Id = new string('b', LargeIdLength) };
        var expected = JsonSerializer.SerializeToUtf8Bytes(content, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        using var inner = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = services, Response = { Body = new YieldingStream(inner) } };

        await new HttpOperationResultExecutor().TryExecuteAsync(http, context, new OkResult<LinkWireWidgetApiResource>(content));

        http.Response.ContentLength.Should().Be(inner.Length);
        Encoding.UTF8.GetString(inner.ToArray()).Should().Be(Encoding.UTF8.GetString(expected));
    }

    [Fact]
    public async Task When_a_large_ok_body_write_finishes_at_once_then_the_write_allocates_less_than_the_body()
    {
        await AssertAllocatesLessThanBodyAsync(inner => inner);
    }

    [Fact]
    public async Task When_a_large_ok_body_write_finishes_after_an_await_then_the_write_allocates_less_than_the_body()
    {
        await AssertAllocatesLessThanBodyAsync(inner => new GatedStream(inner));
    }

    private static async Task AssertAllocatesLessThanBodyAsync(Func<Stream, Stream> wrap)
    {
        var (services, context) = CreateOperationContext();
        var content = new LinkWireWidgetApiResource { Id = new string('c', LargeIdLength) };
        var result = new OkResult<LinkWireWidgetApiResource>(content);
        var executor = new HttpOperationResultExecutor();

        using var inner = new DiscardStream();
        var body = wrap(inner);
        var http = new DefaultHttpContext { RequestServices = services, Response = { Body = body } };

        // Every write, warm-up and measured, starts and finishes on this thread, and the test never awaits an unfinished
        // task, so it never resumes on another thread. ArrayPool<byte>.Shared caches per thread first, and an array given
        // back on another thread can be out of this one's reach: the test used to measure on a thread the warm-ups had
        // not run on, and under load it saw the pool allocate a fresh 1 MiB array for a write that pools correctly (#228).
        // Warm up: the first writes size the pool's arrays, the serializer's metadata and the thread's buffer.
        for (var i = 0; i < 3; i++)
        {
            await WriteOnThisThreadAsync(executor, http, context, result, body);
        }

        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        await WriteOnThisThreadAsync(executor, http, context, result, body);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Environment.CurrentManagedThreadId.Should().Be(thread, "the whole write must be counted on the thread that made it");
        http.Response.ContentLength.Should().BeGreaterThan(LargeIdLength);
        allocated.Should().BeLessThan(LargeIdLength / 2, "a ~250 KB body must be serialised into pooled memory, not into arrays of its own");
    }

    private static Task WriteOnThisThreadAsync(HttpOperationResultExecutor executor, HttpContext http, ApiOperationContext context, OperationResult result, Stream body)
    {
        var write = executor.TryExecuteAsync(http, context, result);

        if (body is GatedStream gated)
        {
            write.IsCompleted.Should().BeFalse("the body stream's write is held open, so the response must still be writing");
            gated.CompletePendingWrite();
        }

        write.IsCompletedSuccessfully.Should().BeTrue("the write's continuation runs on the thread that completes it");

        return write;
    }

    private static (IServiceProvider Services, ApiOperationContext Context) CreateOperationContext()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddBlueprintApi<IntegrationTestBlueprintApp, IntegrationTestBlueprintAppExecutor>()
            .BuildServiceProvider();
        var app = services.GetRequiredService<IntegrationTestBlueprintApp>();

        return (services, new ApiOperationContext(services, app, app.FindOperation(typeof(GetLinkWireWidgetQuery)), CancellationToken.None));
    }

    /// <summary>
    /// Forwards a write after an await, so the write does not finish at once, as Kestrel's does when its output is backed up.
    /// </summary>
    private sealed class YieldingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// Holds each write open until <see cref="CompletePendingWrite"/>, as Kestrel's is held while its output is backed up,
    /// and then finishes it on the calling thread: the continuations run there rather than on the thread pool.
    /// </summary>
    private sealed class GatedStream(Stream inner) : Stream
    {
        private TaskCompletionSource? _pending;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void CompletePendingWrite()
        {
            var pending = this._pending ?? throw new InvalidOperationException("No write is waiting.");
            this._pending = null;

            // A continuation is not run inline on a thread that has a synchronisation context, as the test runner's
            // threads do, and goes to the thread pool instead; without one, SetResult runs the rest of the write here.
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);

            try
            {
                pending.SetResult();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(context);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Continuations are not forced onto the thread pool, and the awaits do not return to a synchronisation
            // context, so CompletePendingWrite runs the rest of the write before it returns.
            this._pending = new TaskCompletionSource();
            await this._pending.Task.ConfigureAwait(false);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// A body stream that finishes every write at once and keeps nothing.
    /// </summary>
    private sealed class DiscardStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }
}
