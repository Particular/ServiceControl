namespace ServiceControl.TimeoutManagement;

using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Connection;

/// <summary>
/// Adds the queue the component receives timeout events on to the connection details. Endpoints send timeout events
/// only when the key is present. The key is a plain string, as the error queue is, so it keeps that key's PascalCase spelling.
/// </summary>
sealed class TimeoutManagementPlatformConnectionDetailsProvider(string timeoutManagementQueue) : IProvidePlatformConnectionDetails
{
    public const string Key = "TimeoutManagementQueue";

    public Task ProvideConnectionDetails(PlatformConnectionDetails connection, CancellationToken cancellationToken = default)
    {
        connection.Add(Key, timeoutManagementQueue);
        return Task.CompletedTask;
    }
}
