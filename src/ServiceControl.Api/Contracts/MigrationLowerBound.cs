namespace ServiceControl.Api.Contracts;

/// <summary>What bounds a background category's copy from below.</summary>
public enum MigrationLowerBound
{
    /// <summary><see cref="MigrationCopyRange.CopiesFrom"/> holds the oldest instant copied.</summary>
    Date,
    /// <summary>The copy goes back to the oldest row RavenDB holds.</summary>
    None
}
