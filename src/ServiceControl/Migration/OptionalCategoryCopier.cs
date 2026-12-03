namespace ServiceControl.Migration;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Migration.Checks;
using ServiceControl.Persistence;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Copies the optional categories that have an unfinished, unpaused progress row, once when ServiceControl has started and again after each <see cref="Wake" />.
/// </summary>
sealed class OptionalCategoryCopier(IServiceProvider services, Settings settings, IHostApplicationLifetime lifetime, ILogger<OptionalCategoryCopier> logger) : BackgroundService
{
    // Holds at most one wake, so wakes during a pass run one more pass after it.
    readonly Channel<bool> wakes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>
    /// Asks for another pass, to pick up an optional category whose progress row was written after the last one.
    /// </summary>
    public void Wake() => wakes.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            await started.Task.WaitAsync(cancellationToken);

            while (true)
            {
                try
                {
                    await Copy(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "The online migration stopped. ServiceControl remains available. Check migration progress before restarting.");
                }

                await wakes.Reader.ReadAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    async Task Copy(CancellationToken cancellationToken)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        if (store is null)
        {
            return;
        }

        var checkpoints = await store.ReadAll(cancellationToken);
        var pending = checkpoints
            .Where(checkpoint => MigrationCategoryRegistry.Find(checkpoint.CategoryId)?.Kind == MigrationCategoryKind.Optional)
            .Where(checkpoint => !checkpoint.State.IsFinished() && !checkpoint.State.IsFailed() && checkpoint.State != MigrationCategoryState.Paused)
            .Select(checkpoint => checkpoint.CategoryId)
            .ToHashSet(StringComparer.Ordinal);
        if (pending.Count == 0)
        {
            return;
        }

        await new MigrationIsReleasedCheck(services.GetService<AllowUnreleasedMigration>()).Run(cancellationToken);
        var target = services.GetRequiredService<IMigrationTarget>();
        await using var source = PersistenceFactory.CreateMigrationSource(settings);
        var copyable = MigrationStartup.CopyableCategoryIds(source.SupportedCategoryIds, target.SupportedCategoryIds);
        var options = MigrationEngineOptions.FromSettings(Settings.SettingsRootNamespace);
        var engine = new MigrationEngine(source, target, store, services.GetRequiredService<TimeProvider>(), options,
            services.GetRequiredService<ILogger<MigrationEngine>>());
        var categories = engine.SelectCategories(MigrationCategoryKind.Optional)
            .Where(category => pending.Contains(category.Id) && copyable.Contains(category.Id))
            .ToArray();
        if (categories.Length == 0)
        {
            return;
        }

        await target.Open(cancellationToken);
        try
        {
            await source.Open(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await MigrationStartup.RecordSourceOutage(store, categories, exception, cancellationToken);
            logger.LogError(exception, "The online migration cannot open its source. ServiceControl remains available. Restart ServiceControl to try again.");
            return;
        }

        await MigrationStartupCheckRunner.Run(source.ContributedChecks(MigrationCategoryKind.Optional), cancellationToken);

        foreach (var category in categories)
        {
            try
            {
                await engine.RunCategoryAsync(category, cancellationToken);
            }
            // ServicePulse pausing or abandoning a category saves its row while the copy runs, so the copy's next save conflicts.
            catch (MigrationCheckpointConflictException exception)
            {
                var current = await store.Read(category.Id, cancellationToken);

                if (current is not null && (current.State == MigrationCategoryState.Paused || current.State.IsFinished()))
                {
                    logger.LogInformation("Optional category {CategoryId} stopped, because it is now {State}", category.Id, current.State.CustomerState());
                }
                else
                {
                    logger.LogWarning(exception, "Optional category {CategoryId} stopped, because something else saved its migration row. A second ServiceControl on the same database, or a save retried after it had already committed, can cause this. The next start or wake carries on from the saved row", category.Id);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Optional category {CategoryId} stopped in this pass, and the other optional categories carry on. The next start or wake tries it again", category.Id);
            }
        }
    }
}
