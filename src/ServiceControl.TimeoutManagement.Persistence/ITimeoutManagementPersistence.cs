namespace ServiceControl.TimeoutManagement.Persistence;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

/// <summary>What the host passes to a persister. The persister owns everything else about its storage.</summary>
public sealed class TimeoutManagementStorageSettings
{
    public required string ConnectionString { get; init; }

    /// <summary>The schema, or the persister's default when null.</summary>
    public string? Schema { get; init; }

    public int CommandTimeoutSeconds { get; init; } = 30;
}

public interface ITimeoutManagementPersistence
{
    /// <summary>Registers the stores for a running host.</summary>
    void AddPersistence(IServiceCollection services);

    /// <summary>Registers what setup needs to create or upgrade the storage.</summary>
    void AddInstaller(IServiceCollection services);
}

/// <summary>Created by a persister assembly. The host finds the type through the persister manifest.</summary>
public interface ITimeoutManagementPersistenceConfiguration
{
    string DefaultSchema { get; }

    ITimeoutManagementPersistence Create(TimeoutManagementStorageSettings settings);
}

public interface ITimeoutManagementDatabaseMigrator
{
    Task ApplyMigrations(CancellationToken cancellationToken = default);

    Task<bool> HasPendingMigrations(CancellationToken cancellationToken = default);
}

/// <summary>
/// Lets the host tell the component which timeouts have a failed message in the error store. The component
/// does not read the error store, so the host supplies this when it has one.
/// </summary>
public interface IFailedTimeoutLookup
{
    Task<IReadOnlyCollection<string>> GetFailedTimeoutIds(CancellationToken cancellationToken = default);
}

public sealed class NoFailedTimeoutLookup : IFailedTimeoutLookup
{
    public Task<IReadOnlyCollection<string>> GetFailedTimeoutIds(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<string>>([]);
}
