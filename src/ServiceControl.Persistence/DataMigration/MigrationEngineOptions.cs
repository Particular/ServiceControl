namespace ServiceControl.Persistence.DataMigration;

using System;
using ServiceControl.Configuration;

/// <summary>
/// The engine's tuning: how many skipped rows stop a category.
/// A category stops only when its skipped rows pass both the percentage and the minimum count.
/// </summary>
public sealed record MigrationEngineOptions(
    int HaltThresholdPercent,
    int HaltThresholdMinimum)
{
    public static readonly TimeSpan DefaultBodyRetryBackoff = TimeSpan.FromMilliseconds(200);

    /// <summary>How long to wait before trying again to read a message body that failed. Not read from settings.</summary>
    public TimeSpan BodyRetryBackoff { get; init; } = DefaultBodyRetryBackoff;

    /// <summary>
    /// Reads the options from the instance's settings. Anything not set takes the default from
    /// <see cref="MigrationSettings" />.
    /// </summary>
    public static MigrationEngineOptions FromSettings(SettingsRootNamespace settingsRootNamespace)
    {
        var haltPercent = SettingsReader.Read(settingsRootNamespace, MigrationSettings.HaltThresholdPercentKey, MigrationSettings.DefaultHaltThresholdPercent);
        var haltMinimum = SettingsReader.Read(settingsRootNamespace, MigrationSettings.HaltThresholdMinimumKey, MigrationSettings.DefaultHaltThresholdMinimum);

        return new MigrationEngineOptions(haltPercent, haltMinimum);
    }
}
