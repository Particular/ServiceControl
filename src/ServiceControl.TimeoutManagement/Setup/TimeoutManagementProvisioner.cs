namespace ServiceControl.TimeoutManagement.Setup;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ServiceControl.TimeoutManagement.Persistence;

public enum ProvisioningOutcome
{
    Complete,
    SchemaFailed,
    QueueFailed
}

/// <summary>
/// Creates what the component needs during setup. In a primary the component is an addition to an existing install, so a failure here
/// is a warning that leaves the component inactive and never fails the setup of the error component. The dedicated host has no other
/// job, so it asks for failures to be thrown.
/// </summary>
public sealed class TimeoutManagementProvisioner(ITimeoutManagementDatabaseMigrator migrator, ILogger logger)
{
    public async Task<ProvisioningOutcome> Provision(
        TimeoutManagementSettings settings,
        string schema,
        Func<string, CancellationToken, Task>? provisionQueue,
        bool throwOnFailure,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await migrator.ApplyMigrations(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (!throwOnFailure)
        {
            logger.LogWarning(e,
                "Timeout management is not set up and stays inactive. The setup could not create or migrate the schema '{Schema}': {Reason}. " +
                "Grant the login of the setup CREATE SCHEMA on the database and CREATE TABLE in the schema, or create the schema '{Schema}' and grant the login rights to create tables in it, then run --setup again. " +
                "The error component is not affected. To stop this warning, set TimeoutManagement/Enabled to false",
                schema, e.Message, schema);
            return ProvisioningOutcome.SchemaFailed;
        }

        if (provisionQueue is null)
        {
            logger.LogInformation("Queue creation is skipped, so the queue {Queue} has to exist before timeout events are sent to it", settings.Queue);
        }
        else
        {
            try
            {
                await provisionQueue(settings.Queue, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (!throwOnFailure)
            {
                logger.LogWarning(e,
                    "Timeout management is not set up and stays inactive. The setup could not create the queue '{Queue}': {Reason}. " +
                    "Grant the login of the setup the right to create queues on the transport, or create the queue '{Queue}' yourself, then run --setup again. " +
                    "The error component is not affected. To stop this warning, set TimeoutManagement/Enabled to false",
                    settings.Queue, e.Message, settings.Queue);
                return ProvisioningOutcome.QueueFailed;
            }
        }

        await migrator.MarkSetupComplete(cancellationToken).ConfigureAwait(false);
        return ProvisioningOutcome.Complete;
    }
}
