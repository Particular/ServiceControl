namespace ServiceControl.Migration.Guided;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Counts the rows of each unfinished required category and keeps the counts for verify.
/// </summary>
sealed class RowsToCopyStep : IMigrationStep
{
    public string Title => "Rows to copy";

    public bool AppliesTo(MigrationRun run) => run.State != MigrationRunState.RequiredSettled;

    public async Task<int?> Run(MigrationRun run, CancellationToken cancellationToken = default)
    {
        var finished = run.CheckpointsAtStart.Where(checkpoint => checkpoint.State.IsFinished()).Select(checkpoint => checkpoint.CategoryId).ToHashSet();

        foreach (var category in run.ToCopy.Where(category => !finished.Contains(category.Id)))
        {
            // The name goes out before the count, so a count that waits on the source shows which category it is on.
            run.Console.Write($"   {category.Id,-40}");
            long count;

            try
            {
                count = await run.Source.Count(category, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                run.Console.WriteLine();
                throw;
            }
            catch (Exception)
            {
                run.Console.WriteLine();
                throw;
            }

            run.Counts[category.Id] = count;
            run.Console.WriteLine($"{count,12:N0}");
        }

        BackgroundCopyNote.Write(run.Console, run.CheckpointsAtStart, "   Not counted here, because they copy in the background after ServiceControl starts:");

        return null;
    }
}
