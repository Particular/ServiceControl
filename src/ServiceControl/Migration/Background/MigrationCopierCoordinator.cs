#nullable enable
namespace ServiceControl.Migration;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// What the status API and the background copier share: the token that stops the current run, a snapshot of what
/// the copier is doing, the resume signal that starts the next run, and the hold on decisions about the checkpoint
/// rows. One per process.
/// </summary>
sealed class MigrationCopierCoordinator(TimeProvider timeProvider) : IDisposable
{
    readonly Lock gate = new();
    readonly SemaphoreSlim rows = new(1, 1);
    CancellationTokenSource? run;
    TaskCompletionSource engineStopped = CompletedSignal();
    TaskCompletionSource resumeSignalled = NewSignal();
    long resumeGeneration;
    long resumeGenerationConsumed;
    volatile MigrationCopierSnapshot snapshot = new(MigrationCopierRunState.Idle, null, null, null, null);

    public MigrationCopierSnapshot Snapshot => snapshot;

    /// <summary>
    /// Holds off every other decision about the checkpoint rows until the handle is disposed. The status API holds it for
    /// every action, and the copier for its decisions at the start and the end of a run.
    /// </summary>
    public async Task<IDisposable> Exclusive(CancellationToken cancellationToken = default)
    {
        await rows.WaitAsync(cancellationToken);
        return new Hold(rows);
    }

    /// <summary>
    /// Says a new run is deciding what to do. A copier that stopped on an error is idle from then on: the run ends with
    /// a state of its own, whether it begins, fails or returns without beginning, so the earlier run's error is no longer
    /// what the copier is doing. The times of the earlier run are kept.
    /// </summary>
    public void ClearStoppedState()
    {
        lock (gate)
        {
            if (snapshot.RunState == MigrationCopierRunState.Stopped)
            {
                snapshot = snapshot with { RunState = MigrationCopierRunState.Idle, LastError = null };
            }
        }
    }

    /// <summary>
    /// Starts a run under a token that the host's stop or <see cref="StopRun" /> cancels, and consumes every resume
    /// signalled so far, because the run that starts now already acts on them.
    /// </summary>
    public CancellationToken BeginRun(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (run is not null)
            {
                throw new InvalidOperationException("A background copy run is already active.");
            }

            run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            engineStopped = NewSignal();
            resumeGenerationConsumed = resumeGeneration;
            snapshot = new(MigrationCopierRunState.Running, null, timeProvider.GetUtcNow().UtcDateTime, null, null);

            return run.Token;
        }
    }

    /// <summary>
    /// Names the category the run copies now, and remembers when it started and how many rows its checkpoint had
    /// accounted for by then, which the status measures the run's rate from.
    /// </summary>
    /// <param name="categoryId">The category the run starts copying.</param>
    /// <param name="processedCount">The row's copied, skipped and already present counts added up, as they stand before the category's first batch in this run.</param>
    public void Report(string categoryId, long processedCount)
    {
        lock (gate)
        {
            snapshot = snapshot with
            {
                CurrentCategoryId = categoryId,
                CategoryStartedAt = timeProvider.GetUtcNow().UtcDateTime,
                ProcessedAtCategoryStart = processedCount
            };
        }
    }

    /// <summary>
    /// Says the engine has returned or thrown, which is what <see cref="StopRun" /> waits for. Called before the
    /// source is disposed, because disposing an embedded source takes as long as its own shutdown budget.
    /// </summary>
    public void EngineStopped()
    {
        lock (gate)
        {
            engineStopped.TrySetResult();
        }
    }

    public void EndRun(MigrationCopierRunState endState, string? error = null)
    {
        if (endState is not (MigrationCopierRunState.Idle or MigrationCopierRunState.Stopped))
        {
            throw new ArgumentOutOfRangeException(nameof(endState), endState, "A run ends Idle or Stopped.");
        }

        lock (gate)
        {
            run?.Dispose();
            run = null;
            engineStopped.TrySetResult();
            snapshot = snapshot with
            {
                RunState = endState,
                CurrentCategoryId = null,
                CategoryStartedAt = null,
                ProcessedAtCategoryStart = 0,
                StoppedAt = timeProvider.GetUtcNow().UtcDateTime,
                LastError = error
            };
        }
    }

    /// <summary>
    /// Completes once a resume has been signalled since the last run began, or at once when one already has, so a
    /// resume that arrives before the loop gets here is not lost. Throws when the host stops first.
    /// </summary>
    public async Task WaitForResume(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signalled;

            lock (gate)
            {
                if (resumeGeneration > resumeGenerationConsumed)
                {
                    // Consumed here as well as in BeginRun, or a run that returns before it begins, with nothing it can copy, would loop without waiting.
                    resumeGenerationConsumed = resumeGeneration;
                    return;
                }

                signalled = resumeSignalled.Task;
            }

            await signalled.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Wakes the loop to start a run: after any action or date change from the status API.
    /// </summary>
    public void SignalResume()
    {
        lock (gate)
        {
            resumeGeneration++;
            resumeSignalled.TrySetResult();
            resumeSignalled = NewSignal();
        }
    }

    /// <summary>
    /// Cancels the current run and waits up to <paramref name="wait" /> for the engine to stop. True when no run is
    /// active by then, false when the engine is still stopping. A zero wait answers at once.
    /// </summary>
    public async Task<bool> StopRun(TimeSpan wait, CancellationToken cancellationToken = default)
    {
        Task stopped;

        lock (gate)
        {
            if (run is null)
            {
                return true;
            }

            snapshot = snapshot with { RunState = MigrationCopierRunState.Stopping };
            run.Cancel();
            stopped = engineStopped.Task;
        }

        try
        {
            await stopped.WaitAsync(wait, timeProvider, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            run?.Cancel();
            run?.Dispose();
            run = null;
            engineStopped.TrySetResult();
        }

        rows.Dispose();
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static TaskCompletionSource CompletedSignal()
    {
        var signal = NewSignal();
        signal.TrySetResult();
        return signal;
    }

    sealed class Hold(SemaphoreSlim held) : IDisposable
    {
        int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                held.Release();
            }
        }
    }
}
