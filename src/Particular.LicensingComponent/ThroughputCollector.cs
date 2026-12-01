namespace Particular.LicensingComponent;

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using AuditThroughput;
using Contracts;
using Microsoft.Extensions.Logging;
using MonitoringThroughput;
using Particular.LicensingComponent.Report.Utility;
using Persistence;
using Report;
using ServiceControl.Transports.BrokerThroughput;
using Shared;
using QueueThroughput = Report.QueueThroughput;

public class ThroughputCollector(ILogger<ThroughputCollector> logger, ILicensingDataStore dataStore, ThroughputSettings throughputSettings, IAuditQuery auditQuery, MonitoringService monitoringService, IEnumerable<IEnvironmentDataProvider> environmentDataProviders, IBrokerThroughputQuery? throughputQuery = null)
    : IThroughputCollector
{
    public async Task<ThroughputConnectionSettings> GetThroughputConnectionSettingsInformation(CancellationToken cancellationToken = default)
    {
        var throughputConnectionSettings = new ThroughputConnectionSettings
        {
            ServiceControlSettings = ServiceControlSettings.GetServiceControlConnectionSettings(),
            MonitoringSettings = throughputSettings.TransportType == "MSMQ" ? ServiceControlSettings.GetMonitoringConnectionSettings() : [],
            BrokerSettings = throughputQuery?.Settings.Select(pair => new ThroughputConnectionSetting($"{ThroughputSettings.SettingsNamespace.Root}/{pair.Key}", pair.Description)).ToList() ?? []
        };
        return await Task.FromResult(throughputConnectionSettings);
    }

    public async Task<ConnectionTestResults> TestConnectionSettings(CancellationToken cancellationToken = default)
    {
        var tasks = new List<Task>();
        var brokerTask = Task.FromResult(new ConnectionSettingsTestResult { ConnectionSuccessful = false, ConnectionErrorMessages = [] });

        if (throughputQuery != null)
        {
            brokerTask = throughputQuery.TestConnection(cancellationToken).ContinueWith(task =>
            {
                var (success, errors, diagnostics) = task.Result;
                return new ConnectionSettingsTestResult { ConnectionSuccessful = success, ConnectionErrorMessages = errors, Diagnostics = diagnostics };
            }, cancellationToken);
            tasks.Add(brokerTask);
        }

        var auditTask = auditQuery.TestAuditConnection(cancellationToken);
        tasks.Add(auditTask);

        var monitoringTask = monitoringService.TestMonitoringConnection(cancellationToken);
        tasks.Add(monitoringTask);

        await Task.WhenAll(tasks);

        var connectionTestResults = new ConnectionTestResults(transport, auditTask.Result, monitoringTask.Result, brokerTask.Result);

        return await Task.FromResult(connectionTestResults);
    }

    public async Task UpdateUserIndicatorsOnEndpoints(List<UpdateUserIndicator> userIndicatorUpdates, CancellationToken cancellationToken = default) =>
        await dataStore.UpdateUserIndicatorOnEndpoints(userIndicatorUpdates, cancellationToken);

    public async Task<List<string>> GetReportMasks(CancellationToken cancellationToken = default) => await dataStore.GetReportMasks(cancellationToken);
    public async Task UpdateReportMasks(List<string> reportMaskUpdates, CancellationToken cancellationToken = default) => await dataStore.SaveReportMasks(reportMaskUpdates, cancellationToken);

    public async Task<List<EndpointThroughputSummary>> GetThroughputSummary(CancellationToken cancellationToken = default)
    {
        var endpointSummaries = new List<EndpointThroughputSummary>();

        await foreach (var endpointData in GetDistinctEndpointData(null, cancellationToken))
        {
            var dailyThroughput = endpointData.ThroughputData.DailyThroughput();

            var endpointSummary = new EndpointThroughputSummary
            {
                Name = endpointData.Name,
                NameHash = OneWayHasher.CalculateOneWayHash(endpointData.Name),
                Scope = endpointData.Scope,
                ScopeHash = string.IsNullOrEmpty(endpointData.Scope) ? null : OneWayHasher.CalculateOneWayHash(endpointData.Scope),
                UserIndicator = endpointData.UserIndicator ?? (endpointData.IsKnownEndpoint ? Contracts.UserIndicator.NServiceBusEndpoint.ToString() : string.Empty),
                IsKnownEndpoint = endpointData.IsKnownEndpoint,
                MaxDailyThroughput = dailyThroughput.MaxDailyThroughput(),
                MonthlyThroughput = dailyThroughput.MonthlyThroughput(),
                AverageMonthlyThroughput = dailyThroughput.AverageMonthlyThroughput()
            };

            endpointSummaries.Add(endpointSummary);
        }

        return endpointSummaries;
    }

    public async Task<ReportGenerationState> GetReportGenerationState(CancellationToken cancellationToken = default) =>
        throughputQuery == null ?
            await GetReportGenerationStateForNonBroker(cancellationToken) :
            await GetReportGenerationStateForBroker(cancellationToken);

    async Task<ReportGenerationState> GetReportGenerationStateForBroker(CancellationToken cancellationToken)
    {
        var reportCanBeGenerated = await dataStore.IsThereThroughputForLastXDaysForSource(30, ThroughputSource.Broker, false, cancellationToken);
        var reason = reportCanBeGenerated ? string.Empty : "Need at least one day of usage data in the last 30 days from the configured broker.";

        return new ReportGenerationState(transport)
        {
            ReportCanBeGenerated = reportCanBeGenerated,
            Reason = reason
        };
    }

    async Task<ReportGenerationState> GetReportGenerationStateForNonBroker(CancellationToken cancellationToken)
    {
        var reportCanBeGenerated = await dataStore.IsThereThroughputForLastXDays(30, cancellationToken);
        var reason = reportCanBeGenerated ? string.Empty : $"Need at least one day of usage data in the last 30 days.";

        return new ReportGenerationState(transport)
        {
            ReportCanBeGenerated = reportCanBeGenerated,
            Reason = reason
        };
    }

    public async Task<SignedReport> GenerateThroughputReport(string spVersion, DateTime? reportEndDate, CancellationToken cancellationToken = default)
    {
        var reportMasks = await dataStore.GetReportMasks(cancellationToken);
        var masker = new Masker([.. reportMasks]);

        if (reportEndDate is null || reportEndDate == DateTime.MinValue)
        {
            reportEndDate = DateTime.UtcNow.Date;
        }

        var queueThroughputs = new List<QueueThroughput>();
        List<string> ignoredQueueNames = [];

        await foreach (var endpointData in GetDistinctEndpointData(DateOnly.FromDateTime(reportEndDate.Value), cancellationToken))
        {
            var notAnNsbEndpoint = endpointData.UserIndicator?.Equals(Contracts.UserIndicator.NotNServiceBusEndpoint.ToString(), StringComparison.OrdinalIgnoreCase) ?? false;

            //get all data that we have, including daily values
            var queueThroughput = new QueueThroughput
            {
                NameHash = OneWayHasher.CalculateOneWayHash(endpointData.Name),
                QueueName = masker.Mask(endpointData.Name),
                UserIndicator = endpointData.UserIndicator,
                EndpointIndicators = endpointData.EndpointIndicators ?? [],
                NoDataOrSendOnly = endpointData.ThroughputData.Sum() == 0,
                ScopeHash = string.IsNullOrEmpty(endpointData.Scope) ? "" : OneWayHasher.CalculateOneWayHash(endpointData.Scope),
                Scope = masker.Mask(endpointData.Scope ?? ""),
                Throughput = endpointData.ThroughputData.DailyThroughput().MaxDailyThroughput(),
                DailyThroughputFromAudit = endpointData.ThroughputData.FromSource(ThroughputSource.Audit).Select(s => new DailyThroughput { DateUTC = s.DateUTC, MessageCount = s.MessageCount }).ToArray(),
                DailyThroughputFromMonitoring = endpointData.ThroughputData.FromSource(ThroughputSource.Monitoring).Select(s => new DailyThroughput { DateUTC = s.DateUTC, MessageCount = s.MessageCount }).ToArray(),
                DailyThroughputFromBroker = notAnNsbEndpoint ? [] : endpointData.ThroughputData.FromSource(ThroughputSource.Broker).Select(s => new DailyThroughput { DateUTC = s.DateUTC, MessageCount = s.MessageCount }).ToArray(),
                DailyThroughputFromEndpoint = endpointData.ThroughputData.FromSource(ThroughputSource.Endpoint).Select(s => new DailyThroughput { DateUTC = s.DateUTC, MessageCount = s.MessageCount }).ToArray()
            };

            queueThroughputs.Add(queueThroughput);
        }

        var auditServiceMetadata = await dataStore.GetAuditServiceMetadata(cancellationToken);
        var brokerMetaData = await dataStore.GetBrokerMetadata(cancellationToken);
        var endpointMetadata = await dataStore.GetLicensedEndpointDetails(false, cancellationToken);
        var endpointMetadataAmendments = await dataStore.GetLicensedEndpointDetailsAmendments(cancellationToken);
        var report = new Report.Report
        {
            EndTime = new DateTimeOffset((DateTime)reportEndDate, TimeSpan.Zero),
            CustomerName = throughputSettings.CustomerName, //who the license is registeredTo
            ReportMethod = throughputQuery == null ? "ServiceControl" : "Broker",
            ScopeType = brokerMetaData.ScopeType ?? "",
            Prefix = null,
            MessageTransport = transport,
            ToolType = "Platform Licensing Component",
            ToolVersion = throughputSettings.ServiceControlVersion,
            IgnoredQueues = [.. ignoredQueueNames],
            Queues = [.. queueThroughputs],
            TotalQueues = queueThroughputs.Count,
            // A copy, because the report adds its own keys. The data store can return a shared instance.
            EnvironmentInformation = new EnvironmentInformation { AuditServicesData = new AuditServicesData(auditServiceMetadata.Versions, auditServiceMetadata.Transports), EnvironmentData = new Dictionary<string, string>(brokerMetaData.Data) },
            CustomerLicenseAmendments = (endpointMetadata, endpointMetadataAmendments) switch
            {
                (null, null) => null,
                (null, _) => null,
                (_, null) => null,
                (_, LicensedEndpointDetailsAmendment amendments) when amendments.IsEmpty() => null,
                (LicensedEndpointDetails baseDetails, LicensedEndpointDetailsAmendment amendments) => new LicenseAmendments
                {
                    ExcludedQueues = [.. amendments.ExcludedQueues.Select(qId => new Report.QueueIdentity { NameHash = qId.NameHash, ScopeHash = qId.ScopeHash })],
                    InfrastructureQueues = [.. amendments.InfrastructureQueues.Select(qId => new Report.QueueIdentity { NameHash = qId.NameHash, ScopeHash = qId.ScopeHash })],
                    RemovedEndpointNames = [.. baseDetails.Endpoints.Where(endpoint => endpointMetadataAmendments.RemovedEndpointIds.Contains(endpoint.ClientId)).Select(endpoint => endpoint.Name)],
                    Endpoints = [.. amendments.Endpoints.Select(amended => {
                        var previousEndpoint = baseDetails.Endpoints.FirstOrDefault(endpoint => endpoint.ClientId == amended.ClientId);
                        Contracts.QueueIdentity[] notThisEndpointQueues = [.. amendments.UnassignedQueues, .. amendments.ExcludedQueues, .. amendments.InfrastructureQueues, .. amendments.Endpoints.Where(endpoint => endpoint.ClientId != amended.ClientId).SelectMany(endpoint => endpoint.AmendedQueues)];
                        return new Report.LicensedEndpointAmendment
                        {
                            PreviousName = previousEndpoint?.Name,
                            PreviousNameHash = previousEndpoint is not null ? OneWayHasher.CalculateOneWayHash(previousEndpoint.Name) : null,
                            CurrentName = masker.Mask(amended.Name),
                            CurrentNameHash = OneWayHasher.CalculateOneWayHash(amended.Name),
                            IsSendOnly = amended.Classification == 1,
                            AmendedQueues = [.. amended.AmendedQueues.Select(qId => new Report.QueueIdentity { NameHash = qId.NameHash, ScopeHash = qId.ScopeHash })],
                            RemovedQueues = previousEndpoint is not null ? [.. previousEndpoint.Queues.Where(qId => notThisEndpointQueues.Contains(qId)).Select(qId => new Report.QueueIdentity { NameHash = qId.NameHash, ScopeHash = qId.ScopeHash })] : []
                        };
                    })]
                },
            }
        };

        var auditThroughput = queueThroughputs.SelectMany(w => w.DailyThroughputFromAudit);
        var monitoringThroughput = queueThroughputs.SelectMany(w => w.DailyThroughputFromMonitoring);
        var brokerThroughput = queueThroughputs.SelectMany(w => w.DailyThroughputFromBroker);

        //this will be the date of the first throughput that we have received
        var firstAuditThroughputDate = auditThroughput is not null && auditThroughput.Any() ? auditThroughput.MinBy(m => m.DateUTC)!.DateUTC.ToDateTime(TimeOnly.MinValue) : ((DateTime)reportEndDate).AddDays(-1);
        var firstMonitoringThroughputDate = monitoringThroughput is not null && monitoringThroughput.Any() ? monitoringThroughput.MinBy(m => m.DateUTC)!.DateUTC.ToDateTime(TimeOnly.MinValue) : ((DateTime)reportEndDate).AddDays(-1);
        var firstBrokerThroughputDate = brokerThroughput is not null && brokerThroughput.Any() ? brokerThroughput.MinBy(m => m.DateUTC)!.DateUTC.ToDateTime(TimeOnly.MinValue) : ((DateTime)reportEndDate).AddDays(-1);
        report.StartTime = new DateTimeOffset(new[] { firstAuditThroughputDate, firstMonitoringThroughputDate, firstBrokerThroughputDate }.Min(), TimeSpan.Zero);
        report.ReportDuration = report.EndTime - report.StartTime;

        report.EnvironmentInformation.EnvironmentData[EnvironmentDataType.ServiceControlVersion.ToString()] = throughputSettings.ServiceControlVersion;
        report.EnvironmentInformation.EnvironmentData[EnvironmentDataType.ServicePulseVersion.ToString()] = spVersion;
        report.EnvironmentInformation.EnvironmentData[EnvironmentDataType.AuditEnabled.ToString()] = systemHasAuditEnabled.ToString();
        report.EnvironmentInformation.EnvironmentData[EnvironmentDataType.MonitoringEnabled.ToString()] = systemHasMonitoringEnabled.ToString();

        if (auditServiceMetadata.ConfiguredInstances is { } configuredAuditInstances)
        {
            report.EnvironmentInformation.EnvironmentData["Audit.ConfiguredInstances"] = configuredAuditInstances.ToString(CultureInfo.InvariantCulture);
        }

        if (auditServiceMetadata.LiveInstances is { } liveAuditInstances)
        {
            report.EnvironmentInformation.EnvironmentData["Audit.LiveInstances"] = liveAuditInstances.ToString(CultureInfo.InvariantCulture);
        }

        var auditEnvironmentMetadata = await dataStore.GetAuditEnvironmentMetadata(cancellationToken);

        if (auditEnvironmentMetadata is not null)
        {
            foreach (var (key, value) in AuditEnvironmentDataAggregator.Aggregate(auditEnvironmentMetadata.Instances))
            {
                report.EnvironmentInformation.EnvironmentData["Audit." + key] = value;
            }
        }

        foreach (var environmentDataProvider in environmentDataProviders)
        {
            EnvironmentDatum[] environmentData;

            try
            {
                environmentData = [.. environmentDataProvider.GetData()];
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Environment data provider {EnvironmentDataProvider} could not list what it offers, so none of its data is in the report", environmentDataProvider.GetType().Name);
                continue;
            }

            foreach (var datum in environmentData)
            {
                try
                {
                    report.EnvironmentInformation.EnvironmentData[datum.Key] = await datum.ReadValue(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Environment datum {EnvironmentDatum} could not be read", datum.Key);
                    report.EnvironmentInformation.EnvironmentData[datum.Key] = EnvironmentDatum.ReadFailed;
                }
            }
        }

        var throughputReport = new SignedReport { ReportData = report, Signature = Signature.SignReport(report) };
        return throughputReport;
    }

    public async IAsyncEnumerable<EndpointThroughput> GetDistinctEndpointThroughput(DateOnly? throughputMaxDate = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var endpoints = (await dataStore.GetAllEndpoints(false, cancellationToken)).ToArray();
        var queueNames = endpoints.Select(endpoint => endpoint.SanitizedName).Distinct().ToList();
        //Some brokers will have throughput data for "today" when a throughput report is being run only expecting data up until the end of "yesterday".
        //  Provide throughputMaxDate so that throughput from the non-complete "today" can be filtered out from the resulting ThroughputData constructs
        var endpointThroughputPerQueue = await dataStore.GetEndpointThroughputByQueueName(queueNames, throughputMaxDate, cancellationToken);

        systemHasAuditEnabled = endpointThroughputPerQueue.HasDataFromSource(ThroughputSource.Audit);
        systemHasMonitoringEnabled = endpointThroughputPerQueue.HasDataFromSource(ThroughputSource.Monitoring);

        //group endpoints by sanitized name - so to group throughput recorded from broker, audit and monitoring
        //some brokers use lowercase only so we want to ensure that we are matching on what the user has setup via NSB in terms of nn endpoint name, and what is stored on the broker
        foreach (var endpointGroupPerQueue in endpoints.GroupBy(g => CleanseSanitizedName(g.SanitizedName)))
        {
            //want to display the endpoint name if it's different to the sanitized endpoint name
            var endpointName = endpointGroupPerQueue.FirstOrDefault(endpoint => !string.Equals(endpoint.Id.Name, endpointGroupPerQueue.Key, StringComparison.Ordinal))?.Id.Name ?? endpointGroupPerQueue.Key;

            var throughputData = new List<ThroughputData>();
            foreach (var endpointQueueName in endpointThroughputPerQueue.Keys.Where(k => CleanseSanitizedName(k) == endpointGroupPerQueue.Key))
            {
                if (endpointThroughputPerQueue.TryGetValue(endpointQueueName, out var tempData))
                {
                    throughputData.AddRange(tempData);
                }
            }

            yield return new(endpointName, endpointGroupPerQueue, throughputData);
        }
    }

    async IAsyncEnumerable<EndpointData> GetDistinctEndpointData(DateOnly? throughputMaxDate, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var data in GetDistinctEndpointThroughput(throughputMaxDate, cancellationToken).Where(data => data.ThroughputData.Any(x => x.Any())))
        {
            yield return new EndpointData(
                data.EndpointName,
                data.ThroughputData,
                UserIndicator(data.EndpointGroupPerQueue) ?? null,
                EndpointScope(data.EndpointGroupPerQueue),
                EndpointIndicators(data.EndpointGroupPerQueue),
                IsKnownEndpoint(data.EndpointGroupPerQueue));
        }
    }

    class EndpointData
    {
        internal EndpointData(string name, List<ThroughputData> throughputData, string? userIndicator, string? scope, string[]? endpointIndicators, bool isKnownEndpoint)
        {
            Name = name;
            ThroughputData = throughputData;
            UserIndicator = userIndicator;
            Scope = scope;
            EndpointIndicators = endpointIndicators;
            IsKnownEndpoint = isKnownEndpoint;
        }

        internal string Name { get; }
        internal List<ThroughputData> ThroughputData { get; }
        internal string? UserIndicator { get; }
        internal string? Scope { get; }
        internal string[]? EndpointIndicators { get; }
        internal bool IsKnownEndpoint { get; }
    }

    string CleanseSanitizedName(string endpointName)
    {
        return throughputQuery == null ? endpointName : throughputQuery.SanitizedEndpointNameCleanser(endpointName);
    }
    static string? UserIndicator(IGrouping<string, Endpoint> endpoint) => endpoint.FirstOrDefault(s => !string.IsNullOrEmpty(s.UserIndicator))?.UserIndicator switch
    {
        /*
         * HINT: PlannedToDecommission is a legacy value.
         * The best default for queues that were marked as PlannedToDecommission is to treat them as NServiceBusEndpoint, since the user has indicated that they are still using it.
         * If the user wants to indicate that they are no longer using it, then they should mark it as NServiceBusEndpointNoLongerInUse.
         */
        var userIndicator when userIndicator == Contracts.UserIndicator.PlannedToDecommission.ToString() => Contracts.UserIndicator.NServiceBusEndpoint.ToString(),
        var userIndicator => userIndicator
    };

    static string? EndpointScope(IGrouping<string, Endpoint> endpoint) => endpoint.FirstOrDefault(s => !string.IsNullOrEmpty(s.Scope))?.Scope;

    bool IsKnownEndpoint(IGrouping<string, Endpoint> endpoint) => endpoint.Any(s => s.EndpointIndicators != null && s.EndpointIndicators.Contains(EndpointIndicator.KnownEndpoint.ToString()));

    string[]? EndpointIndicators(IGrouping<string, Endpoint> endpoint) => endpoint.Where(w => w.EndpointIndicators?.Any() == true)?.SelectMany(s => s.EndpointIndicators)?.Distinct()?.ToArray();

    readonly string transport = throughputQuery?.MessageTransport ?? throughputSettings.TransportType;
    internal bool systemHasAuditEnabled;
    internal bool systemHasMonitoringEnabled;
}