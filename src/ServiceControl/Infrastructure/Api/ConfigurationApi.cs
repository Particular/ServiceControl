namespace ServiceControl.Infrastructure.Api;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Configuration;
using Federation.Members;
using Microsoft.Extensions.Logging;
using Monitoring.HeartbeatMonitoring;
using Particular.LicensingComponent.Contracts;
using Particular.ServiceControl.Licensing;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Api;
using ServiceControl.Api.Contracts;
using ServiceControl.Persistence;

class ConfigurationApi(ActiveLicense license, Settings settings, IAuditInstances auditInstances, MassTransitConnectorHeartbeatStatus connectorHeartbeatStatus, IEnumerable<IStorageIdentityProvider> storageIdentityProviders, ILogger<ConfigurationApi> logger) : IConfigurationApi
{
    public Task<RootUrls> GetUrls(string baseUrl, CancellationToken cancellationToken = default)
    {
        if (!baseUrl.EndsWith('/'))
        {
            baseUrl += "/";
        }

        var model = new RootUrls
        {
            EndpointsUrl = baseUrl + "endpoints",
            KnownEndpointsUrl = "/endpoints/known", // relative URI to allow proxying
            SagasUrl = baseUrl + "sagas",
            ErrorsUrl = baseUrl + "errors/{?page,per_page,direction,sort}",
            EndpointsErrorUrl = baseUrl + "endpoints/{name}/errors/{?page,per_page,direction,sort}",
            MessageSearchUrl = baseUrl + "messages/search/{keyword}/{?page,per_page,direction,sort}",
            EndpointsMessageSearchUrl = baseUrl + "endpoints/{name}/messages/search/{keyword}/{?page,per_page,direction,sort}",
            EndpointsMessagesUrl = baseUrl + "endpoints/{name}/messages/{?page,per_page,direction,sort}",
            AuditCountUrl = baseUrl + "endpoints/{name}/audit-count",
            Name = SettingsReader.Read(Settings.SettingsRootNamespace, "Name", "ServiceControl"),
            Description = SettingsReader.Read(Settings.SettingsRootNamespace, "Description", "The management backend for the Particular Service Platform"),
            LicenseStatus = license.IsValid ? "valid" : "invalid",
            LicenseDetails = baseUrl + "license",
            Configuration = baseUrl + "configuration",
            RemoteConfiguration = baseUrl + "configuration/remotes",
            EventLogItems = baseUrl + "eventlogitems",
            ArchivedGroupsUrl = baseUrl + "errors/groups/{classifier?}",
            GetArchiveGroup = baseUrl + "archive/groups/id/{groupId}",
            MyRoutesUrl = baseUrl + "my/routes",
        };

        return Task.FromResult(model);
    }


    public Task<object> GetConfig(CancellationToken cancellationToken = default)
    {
        object content = new
        {
            Host = new
            {
                settings.InstanceName,
                Logging = new
                {
                    settings.LoggingSettings.LogPath,
                    LoggingLevel = settings.LoggingSettings.LogLevel
                }
            },
            DataRetention = new
            {
                settings.AuditRetentionPeriod,
                settings.ErrorRetentionPeriod
            },
            PerformanceTunning = new
            {
                settings.ExternalIntegrationsDispatchingBatchSize
            },
            PersistenceSettings = settings.PersisterSpecificSettings,
            Storage = new
            {
                StorageType = PersistenceManifestLibrary.Find(settings.PersistenceType)?.Name
            },
            Transport = new
            {
                settings.TransportType,
                settings.ErrorLogQueue,
                settings.ErrorQueue,
                settings.ForwardErrorMessages
            },
            Plugins = new
            {
                settings.HeartbeatGracePeriod
            },
            MassTransitConnector = connectorHeartbeatStatus.LastHeartbeat
        };

        return Task.FromResult(content);
    }

    public async Task<RemoteConfiguration[]> GetRemoteConfigs(CancellationToken cancellationToken = default)
    {
        var responses = await auditInstances.Get("configuration", cancellationToken);

        return [.. responses.Select(response =>
        {
            var status = response.Failure == FailureReason.Unavailable ? "unavailable" : "error";
            var version = response.Status == 0 ? "Unknown" : response.Header("X-Particular-Version") ?? "Missing";
            JsonNode config = null;

            if (response.IsSuccess)
            {
                try
                {
                    config = JsonNode.Parse(response.Body);
                    status = "online";
                }
                catch (JsonException)
                {
                    status = "error";
                }
            }

            return new RemoteConfiguration
            {
                ApiUri = ApiUri(response),
                Version = version,
                Status = status,
                Configuration = config
            };
        })];
    }

    public async Task<RemoteEnvironment[]> GetRemoteEnvironments(CancellationToken cancellationToken = default)
    {
        var localMachineNameHash = MachineIdentity.Hash;
        var localStorageIdentity = await LocalStorageIdentity(cancellationToken);
        var responses = await auditInstances.Get("environment", cancellationToken);

        return [.. responses.Select(response =>
        {
            var apiUri = ApiUri(response);
            Dictionary<string, string> environmentData = null;

            // An unreachable remote and one predating the endpoint both leave the data null,
            // and the report omits their keys rather than guessing.
            if (response.IsSuccess)
            {
                try
                {
                    var body = JsonNode.Parse(response.Body);

                    if (body?.AsObject().TryGetPropertyValue("environment_data", out var data) == true && data is JsonObject dataObject)
                    {
                        Dictionary<string, string> collected = [];

                        foreach (var pair in dataObject)
                        {
                            if (pair.Value is not null)
                            {
                                collected[pair.Key] = pair.Value.GetValue<string>();
                            }
                        }

                        var remoteStorageIdentity = ReadStorageIdentity(body);

                        collected["SameMachine"] = AuditSharingClassifier.SameMachine(localMachineNameHash, ReadString(body, "machine_name_hash"));
                        collected["DatabaseSharing"] = AuditSharingClassifier.DatabaseSharing(localStorageIdentity, remoteStorageIdentity);

                        if (remoteStorageIdentity is not null)
                        {
                            collected[AuditEnvironmentMetadata.DatabaseKey] = AuditSharingClassifier.StoreKey(remoteStorageIdentity);
                        }

                        environmentData = collected;
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
                {
                    logger.LogWarning(e, "Could not read the environment data of audit instance {RemoteApiUri}, so the usage report leaves it out", apiUri);
                }
            }
            else if (response.Status == 0)
            {
                logger.LogWarning("Could not read the environment data of audit instance {RemoteApiUri}, so the usage report leaves it out", apiUri);
            }
            else if (!response.IsNotFound)
            {
                logger.LogWarning("Audit instance {RemoteApiUri} answered {StatusCode} for its environment data, so the usage report leaves it out", apiUri, response.Status);
            }

            return new RemoteEnvironment
            {
                ApiUri = apiUri,
                EnvironmentData = environmentData
            };
        })];
    }

    /// <summary>
    /// The audit instance address without <c>api/</c>, as RemoteInstances lists it.
    /// </summary>
    static string ApiUri(MemberResponse response) => new Uri(response.Member.BaseUri(Surface.Audit)!, "..").ToString();

    async Task<HashedStorageIdentity> LocalStorageIdentity(CancellationToken cancellationToken)
    {
        var provider = storageIdentityProviders.FirstOrDefault();

        if (provider is null)
        {
            return null;
        }

        try
        {
            return AuditSharingClassifier.Hash(await provider.GetIdentity(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    static HashedStorageIdentity ReadStorageIdentity(JsonNode body)
    {
        if (body?.AsObject().TryGetPropertyValue("storage_identity", out var identity) != true || identity is not JsonObject identityObject)
        {
            return null;
        }

        var engine = ReadString(identityObject, "engine");
        var serverHash = ReadString(identityObject, "server_hash");
        var databaseHash = ReadString(identityObject, "database_hash");

        if (engine is null || serverHash is null || databaseHash is null)
        {
            return null;
        }

        return new HashedStorageIdentity(engine, serverHash, databaseHash, ReadString(identityObject, "schema_hash"));
    }

    static string ReadString(JsonNode node, string propertyName) =>
        node?.AsObject().TryGetPropertyValue(propertyName, out var value) == true && value is JsonValue ? value.GetValue<string>() : null;
}