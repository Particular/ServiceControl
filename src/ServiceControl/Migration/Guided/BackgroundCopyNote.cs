namespace ServiceControl.Migration.Guided;

using System.Collections.Generic;
using System.Linq;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Names the data the offline command leaves for ServiceControl to copy after it starts.
/// </summary>
static class BackgroundCopyNote
{
    /// <summary>
    /// Writes the optional categories that are not Done or Abandoned between the two texts.
    /// Writes nothing when there are none.
    /// </summary>
    public static void Write(MigrationConsole console, IReadOnlyList<MigrationCheckpoint> checkpoints, string intro, string ending = null)
    {
        var finished = checkpoints.Where(checkpoint => checkpoint.State.IsFinished()).Select(checkpoint => checkpoint.CategoryId).ToHashSet();
        var unfinished = MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && !finished.Contains(category.Id)).ToArray();

        if (unfinished.Length == 0)
        {
            return;
        }

        console.WriteLine();
        console.WriteLine(intro);

        foreach (var category in unfinished)
        {
            console.WriteLine($"   {category.Id}");
        }

        if (ending is not null)
        {
            console.WriteLine(ending);
        }
    }
}
