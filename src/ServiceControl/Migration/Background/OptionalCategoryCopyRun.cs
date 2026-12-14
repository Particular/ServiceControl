#nullable enable
namespace ServiceControl.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Infrastructure.DomainEvents;
using ServiceControl.Migration.Checks;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// One run of the background copy, from reading the checkpoint rows to the outcome the copier loop acts on. A run starts
/// every optional category this build can copy that has no row, as a start with no date would, then copies the optional
/// categories that are neither finished, Failed nor Paused, honours the cancel marker before it creates a source, copies under the coordinator's run token so the status API can stop it, and carries
/// out the abandon a cancel asks for once the engine has stopped. Its decisions at the start and the end of a run hold the
/// coordinator's rows gate, which the status API holds for every action.
/// </summary>
static class OptionalCategoryCopyRun
{
    public static async Task<OptionalCategoryCopyOutcome> Run(IServiceProvider services, IMigrationSourceFactory sourceFactory, MigrationCopierCoordinator coordinator, ILogger logger, CancellationToken cancellationToken = default)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        if (store is null)
        {
            return OptionalCategoryCopyOutcome.NothingToDo;
        }

        try
        {
            using var hold = await coordinator.Exclusive(cancellationToken);
            coordinator.ClearStoppedState();

            var rows = await store.ReadAll(cancellationToken);
            if (rows.Count == 0)
            {
                return OptionalCategoryCopyOutcome.NothingToDo;
            }

            var readiness = services.GetRequiredService<IMigrationTargetReadiness>();
            var timeProvider = services.GetRequiredService<TimeProvider>();

            if (MigrationCheckpointRules.OutstandingOptional(rows).Count == 0 && MigrationCheckpointRules.NotStartedOptional(rows).Count == 0)
            {
                return await FinishedOrWaiting(rows, readiness, cancellationToken);
            }

            if (await readiness.CancelRequestedAt(cancellationToken) is not null)
            {
                return await Abandon(services, store, readiness, timeProvider, logger, cancellationToken);
            }

            if (MigrationCheckpointRules.NotStartedOptional(rows).Count > 0)
            {
                rows = await StartUnstarted(services, sourceFactory, store, readiness, timeProvider, rows, logger, cancellationToken);
            }

            if (MigrationCheckpointRules.OutstandingOptional(rows).Count == 0)
            {
                return OptionalCategoryCopyOutcome.Waiting;
            }

            var plan = await PlanRun(services, sourceFactory, store, timeProvider, rows, cancellationToken);
            if (plan.Categories.Length == 0)
            {
                await plan.Source.DisposeAsync();
                return await FinishedOrWaiting(await store.ReadAll(cancellationToken), readiness, cancellationToken);
            }

            return await Copy(services, coordinator, hold, store, readiness, timeProvider, plan, logger, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            coordinator.EndRun(MigrationCopierRunState.Stopped, exception.Message);
            logger.LogError(exception, "The online migration stopped. ServiceControl remains available. Resume the category from ServicePulse or restart ServiceControl to try again.");
            return OptionalCategoryCopyOutcome.Stopped;
        }
    }

    static async Task<IReadOnlyList<MigrationCheckpoint>> StartUnstarted(IServiceProvider services, IMigrationSourceFactory sourceFactory, IMigrationCheckpointStore store, IMigrationTargetReadiness readiness, TimeProvider timeProvider, IReadOnlyList<MigrationCheckpoint> rows, ILogger logger, CancellationToken cancellationToken)
    {
        await new MigrationIsReleasedCheck(services.GetService<AllowUnreleasedMigration>()).Run(cancellationToken);

        var settings = services.GetRequiredService<Settings>();
        var domainEvents = services.GetRequiredService<IDomainEvents>();
        var target = services.GetRequiredService<IMigrationTarget>();

        await using var source = sourceFactory.CreateSource(Settings.SettingsRootNamespace);
        var copyable = MigrationStartup.CopyableCategoryIds(source.SupportedCategoryIds, target.SupportedCategoryIds);
        var latest = MigrationCopiesFromRules.Latest(await readiness.HostOpenedAt(cancellationToken));

        foreach (var category in MigrationCheckpointRules.NotStartedOptional(rows).Where(category => copyable.Contains(category.Id)))
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var copiesFrom = category.HasWindow
                ? MigrationCopiesFromRules.Earliest(MigrationCopiesFromRules.RetentionFor(category.Id, settings.EventsRetentionPeriod, settings.ErrorRetentionPeriod), now, latest)
                : null;

            MigrationCheckpoint started;

            try
            {
                started = await store.Upsert(MigrationOperatorCommands.StartRow(category.Id, now, copiesFrom), cancellationToken);
            }
            catch (MigrationCheckpointConflictException)
            {
                continue;
            }

            try
            {
                await domainEvents.Raise(new MigrationCategoryStarted { StartedAt = now, CategoryId = category.Id, CopiesFrom = MigrationCheckpointRules.CopiesFromOf(started) }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "{CategoryId} started, but the MigrationCategoryStarted event could not be raised, so the activity feed does not show it.", category.Id);
            }
        }

        return await store.ReadAll(cancellationToken);
    }

    static async Task<Plan> PlanRun(IServiceProvider services, IMigrationSourceFactory sourceFactory, IMigrationCheckpointStore store, TimeProvider timeProvider, IReadOnlyList<MigrationCheckpoint> rows, CancellationToken cancellationToken)
    {
        await new MigrationIsReleasedCheck(services.GetService<AllowUnreleasedMigration>()).Run(cancellationToken);

        var target = services.GetRequiredService<IMigrationTarget>();
        var source = sourceFactory.CreateSource(Settings.SettingsRootNamespace);
        var planned = false;

        try
        {
            var options = MigrationEngineOptions.FromSettings(Settings.SettingsRootNamespace);
            var copyable = MigrationStartup.CopyableCategoryIds(source.SupportedCategoryIds, target.SupportedCategoryIds);
            var engine = new MigrationEngine(source, target, store, timeProvider, options, services.GetRequiredService<ILogger<MigrationEngine>>());
            var pending = rows
                .Where(checkpoint => !checkpoint.State.IsFinished() && !checkpoint.State.IsFailed() && checkpoint.State != MigrationCategoryState.Paused)
                .Select(checkpoint => checkpoint.CategoryId)
                .ToHashSet(StringComparer.Ordinal);

            var categories = new List<MigrationCategory>();
            foreach (var category in engine.SelectCategories(MigrationCategoryKind.Optional))
            {
                if (pending.Contains(category.Id) && copyable.Contains(category.Id) && await engine.SettleIfExhausted(category, cancellationToken) is null)
                {
                    categories.Add(category);
                }
            }

            planned = true;
            return new Plan(source, target, engine, [.. categories]);
        }
        finally
        {
            if (!planned)
            {
                await source.DisposeAsync();
            }
        }
    }

    // Entered holding the rows gate, which it releases once the run has begun, so that opening an embedded source never holds off an action.
    static async Task<OptionalCategoryCopyOutcome> Copy(
        IServiceProvider services,
        MigrationCopierCoordinator coordinator,
        IDisposable hold,
        IMigrationCheckpointStore store,
        IMigrationTargetReadiness readiness,
        TimeProvider timeProvider,
        Plan plan,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var (_, target, engine, categories) = plan;
        await using var source = plan.Source;

        var runToken = coordinator.BeginRun(cancellationToken);
        hold.Dispose();

        string? stopError = null;

        try
        {
            try
            {
                await target.Open(runToken);

                try
                {
                    await source.Open(runToken);
                }
                catch (OperationCanceledException) when (runToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await MigrationStartup.RecordSourceOutage(store, categories, exception, runToken);
                    coordinator.EndRun(MigrationCopierRunState.Stopped, exception.Message);
                    logger.LogError(exception, "The online migration cannot open its source. ServiceControl remains available. Resume a category from ServicePulse or restart ServiceControl to try again, or cancel the copy to abandon what is left.");
                    return OptionalCategoryCopyOutcome.Stopped;
                }

                await EstimateTotals(source, store, categories, logger, runToken);
                await MigrationStartupCheckRunner.Run(source.ContributedChecks(MigrationCategoryKind.Optional), runToken);

                foreach (var category in categories)
                {
                    coordinator.Report(category.Id, Processed(await store.Read(category.Id, runToken)));
                    var error = await CopyCategory(engine, store, category, logger, runToken);
                    stopError ??= error;
                }
            }
            finally
            {
                coordinator.EngineStopped();
            }
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            coordinator.EndRun(MigrationCopierRunState.Idle);

            using (await coordinator.Exclusive(cancellationToken))
            {
                return await readiness.CancelRequestedAt(cancellationToken) is not null
                    ? await Abandon(services, store, readiness, timeProvider, logger, cancellationToken)
                    : OptionalCategoryCopyOutcome.Interrupted;
            }
        }

        if (stopError is not null)
        {
            coordinator.EndRun(MigrationCopierRunState.Stopped, stopError);
            return OptionalCategoryCopyOutcome.Stopped;
        }

        coordinator.EndRun(MigrationCopierRunState.Idle);

        using (await coordinator.Exclusive(cancellationToken))
        {
            return await FinishedOrWaiting(await store.ReadAll(cancellationToken), readiness, cancellationToken);
        }
    }

    /// <summary>
    /// Stores the source total of every planned category that has none before the first one copies, so a waiting category
    /// already shows how many rows it has. A total the source cannot give or the store cannot save stays empty, and the engine
    /// estimates it again when it reaches the category.
    /// </summary>
    static async Task EstimateTotals(IMigrationSource source, IMigrationCheckpointStore store, MigrationCategory[] categories, ILogger logger, CancellationToken cancellationToken)
    {
        foreach (var category in categories)
        {
            if (await store.Read(category.Id, cancellationToken) is not { SourceTotal: null } row || (category.HasWindow && row.StartedAt is null))
            {
                continue;
            }

            if (await MigrationEstimate.Of(source, category, row.CopiesFrom, logger, cancellationToken) is not { } total)
            {
                continue;
            }

            try
            {
                await store.Upsert(row with { SourceTotal = total }, cancellationToken);
            }
            catch (MigrationCheckpointConflictException)
            {
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not save the source total of category {CategoryId}, so its progress shows no total until the copier reaches it", category.Id);
            }
        }
    }

    /// <summary>
    /// Copies one category and returns the error that left it copying, or null. A failure stops only this category, so the
    /// categories after it still copy in this run. A save that conflicts because another writer paused or finished the row
    /// is not an error.
    /// </summary>
    static async Task<string?> CopyCategory(MigrationEngine engine, IMigrationCheckpointStore store, MigrationCategory category, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var result = await engine.RunCategoryAsync(category, cancellationToken);

            // A Blocked row waits for its MustFollow category, which ServicePulse may not have started yet, so it is not a stop.
            return result.State is MigrationCategoryState.NotStarted or MigrationCategoryState.InProgress ? result.LastError : null;
        }
        catch (MigrationCheckpointConflictException exception)
        {
            var current = await store.Read(category.Id, cancellationToken);

            if (current is not null && (current.State == MigrationCategoryState.Paused || current.State.IsFinished()))
            {
                logger.LogInformation("Optional category {CategoryId} stopped, because it is now {State}", category.Id, current.State.CustomerState());
                return null;
            }

            logger.LogWarning(exception, "Optional category {CategoryId} stopped, because something else saved its migration row. A second ServiceControl on the same database can cause this. Resume it from ServicePulse to carry on from the saved row", category.Id);
            return exception.Message;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Optional category {CategoryId} stopped in this run, and the other optional categories carry on. Resume it from ServicePulse or restart ServiceControl to try it again", category.Id);
            return exception.Message;
        }
    }

    static long Processed(MigrationCheckpoint? checkpoint) =>
        checkpoint is null ? 0 : checkpoint.CopiedCount + checkpoint.SkippedCount + checkpoint.AlreadyPresentCount;

    static async Task<OptionalCategoryCopyOutcome> FinishedOrWaiting(IReadOnlyList<MigrationCheckpoint> rows, IMigrationTargetReadiness readiness, CancellationToken cancellationToken)
    {
        if (MigrationCheckpointRules.OutstandingOptional(rows).Count > 0 || MigrationCheckpointRules.NotStartedOptional(rows).Count > 0)
        {
            return OptionalCategoryCopyOutcome.Waiting;
        }

        await readiness.ClearCancelRequested(cancellationToken);
        return OptionalCategoryCopyOutcome.Finished;
    }

    static async Task<OptionalCategoryCopyOutcome> Abandon(IServiceProvider services, IMigrationCheckpointStore store, IMigrationTargetReadiness readiness, TimeProvider timeProvider, ILogger logger, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var rows = await store.ReadAll(cancellationToken);
        var outstanding = MigrationCheckpointRules.OutstandingOptional(rows).ToDictionary(row => row.CategoryId, StringComparer.Ordinal);
        var notStarted = MigrationCheckpointRules.NotStartedOptional(rows).Select(category => category.Id).ToHashSet(StringComparer.Ordinal);
        var abandoned = new List<MigrationCheckpoint>();

        foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional).OrderBy(category => category.Order))
        {
            if (outstanding.TryGetValue(category.Id, out var row))
            {
                abandoned.Add(await store.Upsert(MigrationOperatorCommands.Abandon(row, now), cancellationToken));
            }
            else if (notStarted.Contains(category.Id))
            {
                // A category ServicePulse never started gets an Abandoned row of its own, so the copy is finished and nothing starts it later.
                abandoned.Add(await store.Upsert(MigrationOperatorCommands.AbandonedRow(category.Id, now), cancellationToken));
            }
        }

        await readiness.ClearCancelRequested(cancellationToken);

        var cancelled = new MigrationCancelled
        {
            CancelledAt = now,
            AbandonedCategoryIds = [.. abandoned.Select(row => row.CategoryId)],
            CopiedCount = abandoned.Sum(row => row.CopiedCount),
            SkippedCount = abandoned.Sum(row => row.SkippedCount)
        };

        logger.LogWarning("The data migration was cancelled: {Categories} abandoned after copying {Copied} rows and skipping {Skipped}.",
            string.Join(", ", cancelled.AbandonedCategoryIds), cancelled.CopiedCount, cancelled.SkippedCount);

        try
        {
            await services.GetRequiredService<IDomainEvents>().Raise(cancelled, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The cancellation took effect, but the MigrationCancelled event could not be raised, so the activity feed does not show it.");
        }

        return OptionalCategoryCopyOutcome.Cancelled;
    }

    sealed record Plan(IMigrationSource Source, IMigrationTarget Target, MigrationEngine Engine, MigrationCategory[] Categories);
}
