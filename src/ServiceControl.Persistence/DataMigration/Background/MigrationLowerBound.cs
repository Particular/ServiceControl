namespace ServiceControl.Persistence.DataMigration;

/// <summary>
/// What bounds how far back a windowed category copies, as <see cref="MigrationCopiesFromRules.LowerBound" /> reads it from the row.
/// </summary>
public enum MigrationLowerBound
{
    /// <summary>The row holds a copies-from date.</summary>
    Date,
    /// <summary>Nothing: the walk copies down to the oldest row the source holds.</summary>
    None
}
