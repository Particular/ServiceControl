namespace ServiceControl.Federation.InProcess;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

/// <summary>
/// The response side of an in-process request, doing what a server does: it runs the OnStarting
/// callbacks before the first byte or at completion, then hands the status and headers over while the
/// body keeps streaming through a pipe.
/// </summary>
sealed class InProcessResponse : IHttpResponseFeature, IHttpResponseBodyFeature
{
    public InProcessResponse(PipeWriter output)
    {
        this.output = output;
        Stream = new StartingStream(this, output.AsStream(leaveOpen: true));
        Writer = PipeWriter.Create(Stream, new StreamPipeWriterOptions(leaveOpen: true));
    }

    public int StatusCode { get; set; } = StatusCodes.Status200OK;

    public string? ReasonPhrase { get; set; }

    public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

    public bool HasStarted => started;

    public Stream Stream { get; }

    public PipeWriter Writer { get; }

    /// <summary>
    /// Completes when the status and headers are final, or fails when the response could not start.
    /// </summary>
    public Task Started => headersSent.Task;

    [Obsolete("Use IHttpResponseBodyFeature.Stream")]
    Stream IHttpResponseFeature.Body
    {
        get => Stream;
        set => throw new NotSupportedException("The in-process response body cannot be replaced; wrap IHttpResponseBodyFeature instead.");
    }

    public void OnStarting(Func<object, Task> callback, object state)
    {
        if (started)
        {
            throw new InvalidOperationException("The response has already started.");
        }

        startingCallbacks.Push((callback, state));
    }

    public void OnCompleted(Func<object, Task> callback, object state) => completedCallbacks.Push((callback, state));

    public Task StartAsync(CancellationToken cancellationToken = default) => EnsureStarted();

    public void DisableBuffering()
    {
    }

    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
        SendFileFallback.SendFileAsync(Stream, path, offset, count, cancellationToken);

    public async Task CompleteAsync()
    {
        if (completed)
        {
            return;
        }

        completed = true;
        await EnsureStarted();
        await Writer.CompleteAsync();
        await output.CompleteAsync();
    }

    /// <summary>
    /// What a server sends when the application throws before the response started.
    /// </summary>
    public async Task FailBeforeStart()
    {
        StatusCode = StatusCodes.Status500InternalServerError;
        ReasonPhrase = null;
        Headers.Clear();
        startingCallbacks.Clear();
        starting = null;
        completed = false;
        await CompleteAsync();
    }

    /// <summary>
    /// Ends a body that already started with an error, which the reader sees as a broken stream.
    /// </summary>
    public async Task Abort(Exception exception)
    {
        completed = true;
        headersSent.TrySetException(exception);
        await output.CompleteAsync(exception);
    }

    public async Task FireCompleted()
    {
        while (completedCallbacks.TryPop(out var entry))
        {
            await entry.Callback(entry.State);
        }
    }

    Task EnsureStarted() => starting ??= Start();

    async Task Start()
    {
        while (startingCallbacks.TryPop(out var entry))
        {
            await entry.Callback(entry.State);
        }

        started = true;
        headersSent.TrySetResult();
    }

    readonly PipeWriter output;
    readonly Stack<(Func<object, Task> Callback, object State)> startingCallbacks = new();
    readonly Stack<(Func<object, Task> Callback, object State)> completedCallbacks = new();
    readonly TaskCompletionSource headersSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task? starting;
    volatile bool started;
    bool completed;

    /// <summary>
    /// Starts the response before the first byte of the body is written or flushed.
    /// </summary>
    sealed class StartingStream(InProcessResponse response, Stream inner) : Stream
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

        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await response.EnsureStarted();
            await inner.FlushAsync(cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await response.EnsureStarted();
            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
