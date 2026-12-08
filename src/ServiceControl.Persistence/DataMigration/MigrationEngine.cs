namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>
/// Copies one category at a time from the source to the target, and records where it got to after every batch.
/// The engine knows nothing about either database: what a row is, how it is written and how big a batch can be
/// all come from the source and the target. A category is read in the source's own order with the source's cursor,
/// except a windowed one, which is read newest first down to its copies-from date, with a <see cref="MigrationDateCursor" />.
/// A category that fails comes back as a Failed checkpoint rather than an exception, and no later run copies it until
/// the operator retries or abandons it. An optional category an exception stopped comes back still copying instead,
/// with the error on its row. A shutdown and a checkpoint conflict come out as exceptions, because neither is the
/// category's fault, and so does a failure to save the checkpoint a category stopped or settled on, because then there
/// is no row to record it on.
/// </summary>
public sealed class MigrationEngine(
    IMigrationSource source,
    IMigrationTarget target,
    IMigrationCheckpointStore checkpointStore,
    TimeProvider timeProvider,
    MigrationEngineOptions options,
    ILogger<MigrationEngine> logger)
{
    /// <summary>
    /// How many times a message body is read before the row is skipped as unreadable.
    /// </summary>
    public const int MaxBodyReadAttempts = 3;

    readonly MigrationBodyLoader bodyLoader = new(source, timeProvider, options.BodyRetryBackoff, logger);

    readonly ConcurrentDictionary<string, (long Merged, long Changed)> mergedAndChangedThisRun = new(StringComparer.Ordinal);

    /// <summary>
    /// For each category this engine wrote to, how many rows the target merged into another row and how many it changed on the way in.
    /// The counts are not saved, so they cover only the batches this engine wrote, and a category it resumed counts none from earlier runs.
    /// </summary>
    public IReadOnlyDictionary<string, (long Merged, long Changed)> MergedAndChangedThisRun => mergedAndChangedThisRun;

    readonly ConcurrentQueue<(string CategoryId, MigrationSkippedRow Row)> skippedRows = new();

    /// <summary>
    /// Every row this engine skipped as a fault, with its category and the reason, from the batches it committed.
    /// Harmless skips are counted in <see cref="BenignSkipsThisRun" /> instead, because they can be very many. Nothing here is saved.
    /// </summary>
    public IReadOnlyCollection<(string CategoryId, MigrationSkippedRow Row)> SkippedThisRun => skippedRows;

    readonly ConcurrentDictionary<(string CategoryId, MigrationSkipReason Reason), long> benignSkips = new();

    /// <summary>
    /// How many harmless skips this engine committed, for each category and reason. Nothing here is saved.
    /// </summary>
    public IReadOnlyDictionary<(string CategoryId, MigrationSkipReason Reason), long> BenignSkipsThisRun => benignSkips;

    /// <summary>
    /// The categories of one kind, in the order to copy them.
    /// </summary>
    public IReadOnlyList<MigrationCategory> SelectCategories(MigrationCategoryKind kind) =>
        MigrationCategoryRegistry.All
            .Where(c => c.Kind == kind)
            .OrderBy(c => c.Order)
            .ToArray();

    /// <summary>
    /// Settles a windowed category whose walk has already passed its copies-from date, without calling the source or
    /// the target, and returns the settled row: Complete, or CompleteWithErrors when its stored skip reasons hold a fault,
    /// with its last error cleared. Returns null and saves nothing for any other row, and for a category without a window.
    /// </summary>
    public async Task<MigrationCheckpoint?> SettleIfExhausted(MigrationCategory category, CancellationToken cancellationToken = default)
    {
        if (!category.HasWindow || await checkpointStore.Read(category.Id, cancellationToken) is not { } checkpoint || !MigrationCheckpointRules.RangeIsExhausted(checkpoint))
        {
            return null;
        }

        return await SettleExhausted(checkpoint, cancellationToken);
    }

    /// <summary>
    /// Copies one category, carrying on from its saved cursor, and returns the checkpoint it ended on. A category
    /// already finished, Failed or Paused is returned untouched without reading the source, and so is a windowed one whose
    /// walk has already passed its copies-from date, once it is settled. A run of an optional category that finds no source
    /// total writes the source's estimate.
    /// </summary>
    public async Task<MigrationCheckpoint> RunCategoryAsync(MigrationCategory category, CancellationToken cancellationToken = default)
    {
        var checkpoint = await checkpointStore.Read(category.Id, cancellationToken) ?? NotStarted(category);

        if (checkpoint.State.IsFinished() || checkpoint.State.IsFailed() || checkpoint.State == MigrationCategoryState.Paused)
        {
            return checkpoint;
        }

        var walksNewestFirst = category.HasWindow;

        if (walksNewestFirst && MigrationCheckpointRules.RangeIsExhausted(checkpoint))
        {
            return await SettleExhausted(checkpoint, cancellationToken);
        }

        if (category.MustFollow is { } mustFollowId)
        {
            var predecessor = await checkpointStore.Read(mustFollowId, cancellationToken);
            if (predecessor?.State.IsFinished() != true)
            {
                var predecessorState = predecessor?.State.ToString() ?? "not started";
                var blocked = checkpoint with
                {
                    State = MigrationCategoryState.Blocked,
                    LastError = $"Blocked: {category.Id} must follow {mustFollowId}, which is {predecessorState}"
                };

                logger.LogWarning("Category {CategoryId} did not run: it must follow {PredecessorId}, which is {PredecessorState}",
                    category.Id, mustFollowId, predecessorState);

                return await checkpointStore.Upsert(blocked, cancellationToken);
            }
        }

        var startedAt = checkpoint.StartedAt ?? timeProvider.GetUtcNow().UtcDateTime;
        var sourceTotal = category.Kind == MigrationCategoryKind.Optional && checkpoint.SourceTotal is null
            ? await Estimate(category, (checkpoint with { StartedAt = startedAt }).CopiesFrom, cancellationToken)
            : checkpoint.SourceTotal;

        // A LastError on a row still copying is cleared here, because this start is trying it again.
        // A row ServicePulse resumed before any run stamped StartedAt is stamped here, because its window counts back from it.
        if (checkpoint.State is MigrationCategoryState.NotStarted or MigrationCategoryState.Blocked || checkpoint.LastError is not null || checkpoint.StartedAt is null)
        {
            checkpoint = await checkpointStore.Upsert(checkpoint with
            {
                State = MigrationCategoryState.InProgress,
                StartedAt = startedAt,
                LastProgressAt = timeProvider.GetUtcNow().UtcDateTime,
                SettledAt = null,
                LastError = null,
                SourceTotal = sourceTotal
            }, cancellationToken);
        }
        else if (sourceTotal != checkpoint.SourceTotal)
        {
            checkpoint = await checkpointStore.Upsert(checkpoint with { SourceTotal = sourceTotal }, cancellationToken);
        }

        var copiesFrom = checkpoint.CopiesFrom;

        // Per run, not the persisted totals: the skips an earlier run made stay on the row, so counting them
        // again would stop a run resumed from its cursor on its first batch.
        var skippedThisRun = 0L;
        var processedThisRun = 0L;
        var rowsReadThisRun = 0L;
        // Saved after the try rather than inside it, so a failed save is not caught below as the category's own error.
        MigrationCheckpoint? halt = null;

        try
        {
            var batchSize = await target.BatchSizeFor(category, cancellationToken);
            var walkedTo = walksNewestFirst && checkpoint.Cursor is not null ? MigrationDateCursor.Parse(checkpoint.Cursor) : (MigrationDateCursor?)null;
            var batches = walksNewestFirst
                ? source.ReadNewestFirst(category, walkedTo, copiesFrom, batchSize, cancellationToken)
                : source.Read(category, checkpoint.Cursor, batchSize, cancellationToken);

            await foreach (var batch in batches.WithCancellation(cancellationToken))
            {
                if (walksNewestFirst)
                {
                    walkedTo = RefuseOutOfOrderCursor(category, batch.Cursor, walkedTo, copiesFrom);
                }

                rowsReadThisRun += batch.Rows.Count;

                var batchToWrite = batch;
                // Kept out of checkpoint until the write commits: the catch below saves checkpoint, and a
                // restart re-reads the uncommitted batch and would count these skips twice.
                var bodySkips = 0;
                Dictionary<MigrationSkipReason, long>? bodySkipReasons = null;
                IReadOnlyList<MigrationSkippedRow> bodySkippedRows = [];
                if (category.CarriesBodies)
                {
                    var loaded = await bodyLoader.Load(category, batch, cancellationToken);
                    batchToWrite = batch with { Rows = loaded.Rows };
                    bodySkips = loaded.Skipped.Count;
                    bodySkippedRows = [.. loaded.Skipped.Select(skip => new MigrationSkippedRow(skip.SourceId, skip.Reason))];
                    bodySkipReasons = loaded.Skipped.CountBy(skip => skip.Reason).ToDictionary(count => count.Key, count => (long)count.Value);
                }

                // The target adds its own outcome inside the transaction that writes the rows,
                // so nothing provisional is ever stored.
                var checkpointToExtend = checkpoint with
                {
                    Cursor = batch.Cursor,
                    LastProgressAt = timeProvider.GetUtcNow().UtcDateTime,
                    SkippedCount = checkpoint.SkippedCount + bodySkips,
                    SkipReasons = MigrationCheckpoint.AddSkipReasons(checkpoint.SkipReasons, bodySkipReasons)
                };

                var result = await target.Write(category, batchToWrite, checkpointToExtend, cancellationToken);

                // The target has committed this row, so every halt below settles from it. A halt settling from the
                // older version would be refused by the store as a conflict and lose its reason.
                checkpoint = result.Saved;
                foreach (var skipped in bodySkippedRows.Concat(result.SkippedRows))
                {
                    if (skipped.Reason.IsBenign())
                    {
                        benignSkips.AddOrUpdate((category.Id, skipped.Reason), 1, (_, count) => count + 1);
                    }
                    else
                    {
                        skippedRows.Enqueue((category.Id, skipped));
                    }
                }
                mergedAndChangedThisRun.AddOrUpdate(category.Id, (result.Merged, result.Changed), (_, sum) => (sum.Merged + result.Merged, sum.Changed + result.Changed));

                // The result states the batch's outcome twice, as its own counts and as deltas on the checkpoint
                // it committed. The halt threshold reads the first and status and verify read the second.
                var committed = (result.Saved.CopiedCount - checkpointToExtend.CopiedCount, result.Saved.SkippedCount - checkpointToExtend.SkippedCount, result.Saved.AlreadyPresentCount - checkpointToExtend.AlreadyPresentCount);
                if (committed != (result.Copied, result.Skipped, result.AlreadyPresent))
                {
                    var mismatch = $"The target reported copying {result.Copied}, skipping {result.Skipped} and finding {result.AlreadyPresent} already present in category {category.Id}, but the checkpoint it committed moved by {committed}.";
                    logger.LogError("Category {CategoryId} halted at cursor {Cursor}: {LastError}", category.Id, checkpoint.Cursor, mismatch);
                    halt = checkpoint with { State = MigrationCategoryState.Halted, LastError = mismatch };
                    break;
                }

                processedThisRun += bodySkips + result.Copied + result.Skipped + result.AlreadyPresent;
                skippedThisRun += FaultSkips(bodySkipReasons) + FaultSkips(result.SkipReasons);

                if (HaltThreshold.Exceeded(skippedThisRun, processedThisRun, options.HaltThresholdPercent, options.HaltThresholdMinimum))
                {
                    var reason = $"Halted: {skippedThisRun} of {processedThisRun} rows skipped in this run exceeds the configured threshold of {options.HaltThresholdPercent}% and {options.HaltThresholdMinimum} rows.";
                    logger.LogError("Category {CategoryId} halted at cursor {Cursor}: {LastError}", category.Id, checkpoint.Cursor, reason);
                    halt = checkpoint with { State = MigrationCategoryState.Halted, LastError = reason };
                    break;
                }
            }
        }
        // A shutdown is not a halt: the last committed batch saved its counts with its own rows,
        // so the checkpoint on disk is already correct and resumable.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Another writer holds this row, which no amount of halting resolves. Leave the state alone so their row stands.
        catch (MigrationCheckpointConflictException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var position = checkpoint.Cursor is null ? "at the start" : $"at cursor {checkpoint.Cursor}";
            var reason = $"{ex.GetType().Name} {position}: {ex.Message}";

            // An optional category copies while ServiceControl serves, so an error there waits for the next start rather than for the operator.
            if (category.Kind == MigrationCategoryKind.Optional)
            {
                logger.LogError(ex, "Optional category {CategoryId} stopped at cursor {Cursor} and stays copying until the next start", category.Id, checkpoint.Cursor);
                return await checkpointStore.Upsert(checkpoint with { LastError = $"{reason.TrimEnd('.')}. It stays copying and the next start resumes it from the cursor." }, cancellationToken);
            }

            logger.LogError(ex, "Category {CategoryId} halted at cursor {Cursor}", category.Id, checkpoint.Cursor);
            return await Settle(checkpoint with { State = MigrationCategoryState.Halted, LastError = reason }, cancellationToken);
        }

        if (halt is not null)
        {
            return await Settle(halt, cancellationToken);
        }

        // The one check a category runs on itself, judged over this run because the counts on a resumed row cover earlier runs.
        if (rowsReadThisRun != processedThisRun)
        {
            var reason = $"Halted: {category.Id} read {rowsReadThisRun} rows in this run but the target accounted for {processedThisRun} of them as copied, skipped or already present.";
            logger.LogError("Category {CategoryId} halted at cursor {Cursor}: {LastError}", category.Id, checkpoint.Cursor, reason);
            return await Settle(checkpoint with { State = MigrationCategoryState.Halted, LastError = reason }, cancellationToken);
        }

        var state = FaultSkips(checkpoint.SkipReasons) > 0 ? MigrationCategoryState.CompleteWithErrors : MigrationCategoryState.Complete;
        // A windowed category's total is an index estimate, so falling short of it says nothing about missing rows.
        if (state == MigrationCategoryState.Complete && !walksNewestFirst && checkpoint.SourceTotal is { } counted)
        {
            var accountedFor = checkpoint.CopiedCount + checkpoint.SkippedCount + checkpoint.AlreadyPresentCount;
            if (accountedFor < counted)
            {
                logger.LogWarning("Category {CategoryId} is Done but accounted for {AccountedFor} of the {SourceTotal} rows counted before the copy. {MissingRows} rows are missing. They are usually rows the source removed during the copy, such as by retention, but a reader fault looks the same. For a large gap, compare the source and target counts for the category.",
                    category.Id, accountedFor, counted, counted - accountedFor);
            }
        }

        return await Settle(checkpoint with { State = state }, cancellationToken);
    }

    // A reader that walks the wrong way, past the date, or with another kind of cursor would otherwise commit rows out of
    // range or leave a cursor no later run can resume from.
    static MigrationDateCursor RefuseOutOfOrderCursor(MigrationCategory category, string batchCursor, MigrationDateCursor? previous, DateTime? copiesFrom)
    {
        if (!MigrationDateCursor.TryParse(batchCursor, out var cursor))
        {
            throw new InvalidOperationException($"The source handed back a batch of {category.Id} with the cursor '{batchCursor}', which is not a date cursor, so the copy cannot tell how far back it has walked.");
        }

        if (copiesFrom is { } bound && cursor.At < bound)
        {
            throw new InvalidOperationException($"The source handed back a batch of {category.Id} that reaches back to {cursor.At:O}, before its copies-from date {bound:O}.");
        }

        if (previous is { } before && cursor.At > before.At)
        {
            throw new InvalidOperationException($"The source handed back a batch of {category.Id} at {cursor.At:O}, newer than the {before.At:O} it had already walked back to, so it is not walking newest first.");
        }

        return cursor;
    }

    // The estimate only feeds a progress percentage, so a source that cannot give one must never stop the copy.
    async Task<long?> Estimate(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken)
    {
        try
        {
            return await source.EstimateCount(category, copiesFrom, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not estimate how many rows category {CategoryId} copies, so its progress shows no total until a later run estimates it", category.Id);
            return null;
        }
    }

    async Task<MigrationCheckpoint> SettleExhausted(MigrationCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        logger.LogInformation("Category {CategoryId} settled without reading the source: its cursor {Cursor} is older than its copies-from date {CopiesFrom}",
            checkpoint.CategoryId, checkpoint.Cursor, checkpoint.CopiesFrom);

        return await Settle(checkpoint with
        {
            State = FaultSkips(checkpoint.SkipReasons) > 0 ? MigrationCategoryState.CompleteWithErrors : MigrationCategoryState.Complete,
            LastError = null
        }, cancellationToken);
    }

    // A harmless skip loses nothing, as IsBenign says, so it neither stops a category nor leaves it Failed.
    static long FaultSkips(IReadOnlyDictionary<MigrationSkipReason, long>? skipReasons) =>
        skipReasons is null ? 0 : skipReasons.Where(reason => !reason.Key.IsBenign()).Sum(reason => reason.Value);

    // Halts log before settling: the store shares the target's database, so a failed save would hide the cause.
    Task<MigrationCheckpoint> Settle(MigrationCheckpoint settled, CancellationToken cancellationToken) =>
        checkpointStore.Upsert(settled with { SettledAt = timeProvider.GetUtcNow().UtcDateTime }, cancellationToken);

    static MigrationCheckpoint NotStarted(MigrationCategory category) =>
        new(category.Id, MigrationCategoryState.NotStarted, null, 0, 0, null, null, null, null, null, null);
}
