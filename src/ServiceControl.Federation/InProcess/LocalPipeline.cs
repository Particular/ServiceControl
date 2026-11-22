namespace ServiceControl.Federation.InProcess;

using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

/// <summary>
/// The hosting instance's request pipeline from the capture point onwards, which the local member's
/// requests enter instead of a socket. The host builds its pipeline when it starts, after the
/// federation's hosted services may already be probing, so callers wait for it.
/// </summary>
public sealed class LocalPipeline
{
    public bool IsCaptured => captured.Task.IsCompleted;

    public Task<RequestDelegate> WhenCaptured(CancellationToken cancellationToken = default) => captured.Task.WaitAsync(cancellationToken);

    internal void Capture(RequestDelegate pipeline) => captured.TrySetResult(pipeline);

    readonly TaskCompletionSource<RequestDelegate> captured = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
