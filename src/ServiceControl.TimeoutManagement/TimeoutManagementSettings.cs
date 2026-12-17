namespace ServiceControl.TimeoutManagement;

using System;
using ServiceControl.Configuration;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// The settings group of the timeout component. Every key sits under <c>TimeoutManagement/</c> in the
/// <c>ServiceControl</c> settings namespace.
/// </summary>
public sealed record TimeoutManagementSettings
{
    public const string Group = "TimeoutManagement";

    public bool Enabled { get; init; } = true;

    /// <summary>The queue the component receives events on. Defaults to the primary queue followed by ".timeouts".</summary>
    public required string Queue { get; init; }

    public string? ConnectionString { get; init; }

    public string? Schema { get; init; }

    public int CommandTimeoutSeconds { get; init; } = 30;

    /// <summary>How long after its due time an unfired timeout becomes overdue.</summary>
    public TimeSpan OverdueGracePeriod { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a pending operator request blocks another one for the same timeout.</summary>
    public TimeSpan PendingOperationTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan HistoryRetention { get; init; } = TimeSpan.FromDays(14);

    public TimeSpan TerminalRetention { get; init; } = TimeSpan.FromDays(7);

    /// <summary>How long a completed saga rejects late requests. It has to outlast the longest delay an event can have.</summary>
    public TimeSpan TombstoneRetention { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan OperationRetention { get; init; } = TimeSpan.FromDays(14);

    /// <summary>How long an endpoint instance that sends nothing still counts for the lowest protocol version.</summary>
    public TimeSpan InstanceRetention { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan RetentionSweepInterval { get; init; } = TimeSpan.FromMinutes(1);

    public int RetentionBatchSize { get; init; } = 5000;

    public long ParkingMaxBytes { get; init; } = 100L * 1024 * 1024;

    public TimeSpan ParkingMaxAge { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How many messages the receiver works on at once. It decides how full a batch gets, because a batch is what the receiver has in flight divided
    /// by the writers. Defaults to 256, which fills two batches of 128.
    /// </summary>
    public int IngestionMaxConcurrency { get; init; } = 256;

    public int? IngestionBatchSize { get; init; }

    public int? IngestionMaxParallelWriters { get; init; }

    public TimeSpan IngestionBatchTimeout { get; init; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan TimeToRestartIngestionAfterFailure { get; init; } = TimeSpan.FromSeconds(60);

    public ParkingLimits ParkingLimits => new(ParkingMaxBytes, ParkingMaxAge);

    public static string DefaultQueue(string primaryInstanceName) => $"{primaryInstanceName}.timeouts";

    public static TimeoutManagementSettings Read(SettingsRootNamespace root, string primaryInstanceName, bool validate = true)
    {
        var settings = new TimeoutManagementSettings
        {
            Enabled = ReadValue(root, "Enabled", true),
            Queue = ReadString(root, "Queue") ?? DefaultQueue(primaryInstanceName),
            ConnectionString = ReadString(root, "Database/ConnectionString") ?? SettingsReader.Read<string>(root, "Database/ConnectionString"),
            Schema = ReadString(root, "Database/Schema"),
            CommandTimeoutSeconds = ReadValue(root, "Database/CommandTimeout", 30),
            OverdueGracePeriod = ReadValue(root, "OverdueGracePeriod", TimeSpan.FromMinutes(5)),
            PendingOperationTimeout = ReadValue(root, "PendingOperationTimeout", TimeSpan.FromMinutes(5)),
            HistoryRetention = ReadValue(root, "Retention/History", TimeSpan.FromDays(14)),
            TerminalRetention = ReadValue(root, "Retention/Terminal", TimeSpan.FromDays(7)),
            TombstoneRetention = ReadValue(root, "Retention/SagaTombstone", TimeSpan.FromDays(30)),
            OperationRetention = ReadValue(root, "Retention/Operation", TimeSpan.FromDays(14)),
            InstanceRetention = ReadValue(root, "Retention/EndpointInstance", TimeSpan.FromDays(30)),
            RetentionSweepInterval = ReadValue(root, "Retention/SweepInterval", TimeSpan.FromMinutes(1)),
            RetentionBatchSize = ReadValue(root, "Retention/BatchSize", 5000),
            ParkingMaxBytes = ReadValue(root, "Parking/MaxBytes", 100L * 1024 * 1024),
            ParkingMaxAge = ReadValue(root, "Parking/MaxAge", TimeSpan.FromDays(30)),
            IngestionMaxConcurrency = ReadValue(root, "Ingestion/MaxConcurrency", 256),
            IngestionBatchSize = SettingsReader.Read<int?>(root, $"{Group}/Ingestion/BatchSize"),
            IngestionMaxParallelWriters = SettingsReader.Read<int?>(root, $"{Group}/Ingestion/MaxParallelWriters"),
            IngestionBatchTimeout = ReadValue(root, "Ingestion/BatchTimeout", TimeSpan.FromMilliseconds(100)),
            TimeToRestartIngestionAfterFailure = ReadValue(root, "Ingestion/TimeToRestartAfterFailure", TimeSpan.FromSeconds(60))
        };

        if (validate)
        {
            settings.Validate();
        }

        return settings;
    }

    void Validate()
    {
        Require(string.IsNullOrWhiteSpace(Queue), "Queue", "requires a value");
        Require(OverdueGracePeriod < TimeSpan.Zero, "OverdueGracePeriod", "cannot be negative");
        Require(PendingOperationTimeout <= TimeSpan.Zero, "PendingOperationTimeout", "must be positive");
        Require(HistoryRetention < TimeSpan.FromHours(1), "Retention/History", "must be at least one hour");
        Require(TerminalRetention < TimeSpan.FromHours(1), "Retention/Terminal", "must be at least one hour");
        Require(TombstoneRetention < TimeSpan.FromHours(1), "Retention/SagaTombstone", "must be at least one hour");
        Require(OperationRetention < TimeSpan.FromHours(1), "Retention/Operation", "must be at least one hour");
        Require(RetentionBatchSize < 1, "Retention/BatchSize", "must be at least 1");
        Require(IngestionMaxConcurrency < 1, "Ingestion/MaxConcurrency", "must be at least 1");
        Require(ParkingMaxBytes < 1, "Parking/MaxBytes", "must be at least 1");
        Require(ParkingMaxAge <= TimeSpan.Zero, "Parking/MaxAge", "must be positive");

        static void Require(bool invalid, string key, string rule)
        {
            if (invalid)
            {
                throw new Exception($"Setting {Group}/{key} {rule}.");
            }
        }
    }

    public TimeoutManagementStorageSettings ToStorageSettings(string? sharedConnectionString) => new()
    {
        ConnectionString = ConnectionString ?? sharedConnectionString
            ?? throw new Exception($"Setting {Group}/Database/ConnectionString or Database/ConnectionString requires a value to store timeouts."),
        Schema = Schema,
        CommandTimeoutSeconds = CommandTimeoutSeconds
    };

    static string? ReadString(SettingsRootNamespace root, string key)
    {
        var value = SettingsReader.Read<string>(root, $"{Group}/{key}");
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    static T ReadValue<T>(SettingsRootNamespace root, string key, T defaultValue) => SettingsReader.Read(root, $"{Group}/{key}", defaultValue);
}
