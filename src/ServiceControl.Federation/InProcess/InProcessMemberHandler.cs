namespace ServiceControl.Federation.InProcess;

using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

/// <summary>
/// Sends the local member's requests through the hosting instance's own request pipeline instead of a
/// socket, so the federation calls the hosting instance without knowing an address it can reach itself
/// at. The request still passes every middleware after the capture point, including authentication and
/// authorization, exactly as an external request would.
/// </summary>
sealed class InProcessMemberHandler(LocalPipeline pipeline, IHttpContextFactory contextFactory, ILogger<InProcessMemberHandler> logger) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var application = await WaitForPipeline(cancellationToken);
        var uri = request.RequestUri ?? throw new InvalidOperationException("The request has no URI.");
        var body = request.Content == null ? Stream.Null : await request.Content.ReadAsStreamAsync(cancellationToken);

        var aborted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipe = new Pipe();
        var response = new InProcessResponse(pipe.Writer);
        var features = Features(request, uri, body, response, aborted.Token);

        _ = Task.Run(() => Execute(application, features, response, aborted), CancellationToken.None);

        try
        {
            await response.Started.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Cancel(aborted);
            throw;
        }
        catch (Exception exception)
        {
            throw new HttpRequestException("The hosting instance failed the request before it sent a response.", exception);
        }

        var message = new HttpResponseMessage((HttpStatusCode)response.StatusCode)
        {
            RequestMessage = request,
            Version = HttpVersion.Version11,
            Content = new StreamContent(new ResponseBodyStream(pipe.Reader.AsStream(), aborted))
        };

        if (response.ReasonPhrase != null)
        {
            message.ReasonPhrase = response.ReasonPhrase;
        }

        foreach (var header in response.Headers)
        {
            if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            {
                message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        return message;
    }

    async Task<RequestDelegate> WaitForPipeline(CancellationToken cancellationToken)
    {
        if (!pipeline.IsCaptured)
        {
            logger.LogDebug("Waiting for the hosting instance to build its request pipeline");
        }

        return await pipeline.WhenCaptured(cancellationToken);
    }

    async Task Execute(RequestDelegate application, IFeatureCollection features, InProcessResponse response, CancellationTokenSource aborted)
    {
        var context = contextFactory.Create(features);
        try
        {
            await application(context);
            await response.CompleteAsync();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The hosting instance failed {Method} {Path} sent by the federation", context.Request.Method, context.Request.Path);
            await Fail(response, exception);
        }
        finally
        {
            try
            {
                await response.FireCompleted();
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "A completion callback failed for {Method} {Path} sent by the federation", context.Request.Method, context.Request.Path);
            }

            contextFactory.Dispose(context);
            aborted.Dispose();
        }
    }

    static async Task Fail(InProcessResponse response, Exception exception)
    {
        if (!response.HasStarted)
        {
            try
            {
                await response.FailBeforeStart();
                return;
            }
            catch (Exception secondFailure)
            {
                exception = secondFailure;
            }
        }

        await response.Abort(exception);
    }

    static FeatureCollection Features(HttpRequestMessage request, Uri uri, Stream body, InProcessResponse response, CancellationToken requestAbortedCancellationToken)
    {
        var requestFeature = new HttpRequestFeature
        {
            Protocol = "HTTP/1.1",
            Method = request.Method.Method,
            Scheme = uri.Scheme,
            PathBase = "",
            Path = PathString.FromUriComponent(uri).Value ?? "/",
            QueryString = QueryString.FromUriComponent(uri).Value ?? "",
            RawTarget = uri.PathAndQuery,
            Body = body
        };

        requestFeature.Headers.Host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        foreach (var header in request.Headers)
        {
            requestFeature.Headers.Append(header.Key, header.Value.ToArray());
        }

        if (request.Content != null)
        {
            foreach (var header in request.Content.Headers)
            {
                requestFeature.Headers.Append(header.Key, header.Value.ToArray());
            }
        }

        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(response);
        features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(request.Content != null));
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = requestAbortedCancellationToken });
        features.Set<IHttpRequestIdentifierFeature>(new HttpRequestIdentifierFeature());
        features.Set<IHttpConnectionFeature>(new HttpConnectionFeature
        {
            ConnectionId = Guid.NewGuid().ToString("N"),
            LocalIpAddress = IPAddress.Loopback,
            RemoteIpAddress = IPAddress.Loopback
        });
        return features;
    }

    static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The request already finished
        }
    }

    sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    /// <summary>
    /// The body the caller reads. Disposing it before the end aborts the request, as closing a
    /// connection would, so an application blocked on a full pipe does not wait forever.
    /// </summary>
    sealed class ResponseBodyStream(Stream inner, CancellationTokenSource aborted) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Cancel(aborted);
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
