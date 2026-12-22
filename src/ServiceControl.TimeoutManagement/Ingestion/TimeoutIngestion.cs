namespace ServiceControl.TimeoutManagement.Ingestion;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NServiceBus;
using NServiceBus.Transport;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Ingestion;
using ServiceControl.Transports;

/// <summary>
/// Receives timeout events from the component's queue and writes them in batches. It follows the error ingestion receiver:
/// raw transport infrastructure, a pipeline that batches, and a watchdog that restarts the receiver after a failure.
/// </summary>
class TimeoutIngestion : BackgroundService
{
    public TimeoutIngestion(
        TimeoutManagementSettings settings,
        ITransportCustomization transportCustomization,
        TransportSettings transportSettings,
        TimeoutBatchProcessor processor,
        TimeoutIngestionState state,
        TimeoutIngestionHost host,
        IHostApplicationLifetime applicationLifetime,
        ILogger<TimeoutIngestion> logger)
    {
        this.settings = settings;
        this.transportCustomization = transportCustomization;
        this.processor = processor;
        this.state = state;
        this.host = host;
        this.applicationLifetime = applicationLifetime;
        this.logger = logger;

        var writers = settings.IngestionMaxParallelWriters ?? IngestionSettingsReader.DefaultMaxParallelWriters;
        this.transportSettings = transportSettings;
        var batchSize = IngestionSettingsReader.ResolveBatchSize(settings.IngestionBatchSize, settings.IngestionMaxConcurrency, writers);

        pipeline = new IngestionPipeline(
            new IngestionPipelineSettings
            {
                BatchSize = batchSize,
                MaxWriters = writers,
                BatchTimeout = settings.IngestionBatchTimeout
            },
            IngestBatch,
            logger);

        watchdog = new Watchdog(
            "timeout event ingestion",
            EnsureStarted,
            EnsureStopped,
            ReportFailure,
            state.Clear,
            settings.TimeToRestartIngestionAfterFailure,
            logger);
    }

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await watchdog.Start(OnFailedOnStartup, cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    void OnFailedOnStartup()
    {
        if (host.IsDedicated)
        {
            applicationLifetime.StopApplication();
            return;
        }

        // The watchdog does not try again after a failed first start. The component is optional in the primary, so the primary keeps running
        // and the availability custom check reports the failure.
        logger.LogError("Timeout event ingestion on queue {Queue} did not start and is not retried. ServiceControl keeps running without it", settings.Queue);
        state.ReportError($"{state.LastFailure?.TrimEnd('.', ' ')}. The receiver is not retried. Check that the queue exists and that the transport is reachable, then restart ServiceControl");
    }

    // A failure after the receiver has run is retried by the watchdog, so its advice differs from the advice for a first start that is not retried.
    void ReportFailure(string failure) =>
        state.ReportError(hasStarted
            ? $"{failure.TrimEnd('.', ' ')}. ServiceControl will retry automatically. If retries keep failing, check the ServiceControl logs and verify that the queue exists and the transport is reachable."
            : failure);

    protected override Task ExecuteAsync(CancellationToken cancellationToken = default) => pipeline.Run(cancellationToken);

    async Task IngestBatch(List<MessageContext> contexts, CancellationToken cancellationToken)
    {
        var dispatcher = messageDispatcher ?? throw new InvalidOperationException("The timeout receiver is not running.");
        await processor.Process(contexts, dispatcher, errorQueueAddress, cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Receiving stops first so nothing new enters the pipeline. The infrastructure stays up while the pipeline drains.
            await EnsureReceivingStopped(cancellationToken);
            pipeline.CompleteAdding();
            await base.StopAsync(cancellationToken);
        }
        finally
        {
            await watchdog.Stop(cancellationToken);
        }
    }

    internal async Task EnsureStarted(CancellationToken cancellationToken = default)
    {
        await startStopSemaphore.WaitAsync(cancellationToken);

        try
        {
            if (messageReceiver != null)
            {
                return;
            }

            try
            {
                logger.LogInformation("Starting timeout event ingestion on queue {Queue}", settings.Queue);

                errorQueueAddress = transportCustomization.ToTransportQualifiedQueueName(transportSettings.ErrorQueue);

                transportInfrastructure = await transportCustomization.CreateTransportInfrastructure(
                    settings.Queue,
                    transportSettings,
                    OnMessage,
                    OnError,
                    OnCriticalError,
                    TransportTransactionMode.ReceiveOnly,
                    // The receiver has a concurrency of its own. The primary's setting is tuned for handlers that take a message at a time, and a batch can only
                    // be as full as the number of messages in flight, so sharing it would cap the batches at a handful of events.
                    settings.IngestionMaxConcurrency,
                    cancellationToken);

                messageReceiver = transportInfrastructure.Receivers[settings.Queue];
                messageDispatcher = transportInfrastructure.Dispatcher;

                await messageReceiver.StartReceive(cancellationToken);

                // Commands are accepted only once the receiver runs. The batch processor needs the dispatcher as soon as messages arrive.
                state.Dispatcher = messageDispatcher;
                hasStarted = true;

                logger.LogInformation("Started timeout event ingestion");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    // Cleanup must run even though the start token has expired.
                    await TearDown(CancellationToken.None);
                }
                catch (Exception tearDownException)
                {
                    logger.LogWarning(tearDownException, "Tearing down the timeout event ingestion after a cancelled start failed");
                }

                throw;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to start timeout event ingestion");
                await TearDown(CancellationToken.None);
                throw;
            }
        }
        finally
        {
            startStopSemaphore.Release();
        }
    }

    async Task TearDown(CancellationToken cancellationToken)
    {
        state.Dispatcher = null;

        if (transportInfrastructure == null)
        {
            return;
        }

        try
        {
            if (messageReceiver != null && !receiveStopped)
            {
                await messageReceiver.StopReceive(cancellationToken);
            }
        }
        finally
        {
            await transportInfrastructure.Shutdown(cancellationToken);
            messageReceiver = null;
            transportInfrastructure = null;
            receiveStopped = false;
        }
    }

    async Task OnMessage(MessageContext messageContext, CancellationToken cancellationToken)
    {
        var taskCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        messageContext.SetTaskCompletionSource(taskCompletionSource);

        await using var registration = cancellationToken.Register(() => _ = taskCompletionSource.TrySetCanceled());

        await pipeline.Enqueue(messageContext, cancellationToken);
        await taskCompletionSource.Task;
    }

    async Task<ErrorHandleResult> OnError(ErrorContext errorContext, CancellationToken cancellationToken)
    {
        logger.LogWarning(errorContext.Exception, "Writing timeout events failed. Attempt {Attempt}, the message is received again", errorContext.ImmediateProcessingFailures);

        // Storage is most likely unavailable. Waiting keeps the retry from becoming a busy loop, and the transport stays in charge of the message.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(errorContext.ImmediateProcessingFailures, 10)), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        return ErrorHandleResult.RetryRequired;
    }

    Task OnCriticalError(string failure, Exception exception, CancellationToken cancellationToken)
    {
        logger.LogCritical(exception, "OnCriticalError. '{FailureMessage}'", failure);
        return watchdog.OnFailure(failure, cancellationToken);
    }

    Task WaitToStop(CancellationToken cancellationToken) =>
        startStopSemaphore.Wait(0, CancellationToken.None) ? Task.CompletedTask : startStopSemaphore.WaitAsync(cancellationToken);

    async Task EnsureStopped(CancellationToken cancellationToken)
    {
        await WaitToStop(cancellationToken);

        try
        {
            // A cancelled token stops the receiver as fast as possible and still shuts the infrastructure down.
            await TearDown(new CancellationToken(canceled: true));
        }
        finally
        {
            startStopSemaphore.Release();
        }
    }

    async Task EnsureReceivingStopped(CancellationToken cancellationToken)
    {
        await WaitToStop(cancellationToken);

        try
        {
            if (messageReceiver != null && !receiveStopped)
            {
                await messageReceiver.StopReceive(cancellationToken);
                receiveStopped = true;
            }
        }
        finally
        {
            startStopSemaphore.Release();
        }
    }

    public override void Dispose()
    {
        startStopSemaphore.Dispose();
        base.Dispose();
    }

    readonly SemaphoreSlim startStopSemaphore = new(1);
    readonly TimeoutManagementSettings settings;
    readonly ITransportCustomization transportCustomization;
    readonly TransportSettings transportSettings;
    readonly TimeoutBatchProcessor processor;
    readonly TimeoutIngestionState state;
    readonly TimeoutIngestionHost host;
    readonly IHostApplicationLifetime applicationLifetime;
    readonly ILogger<TimeoutIngestion> logger;
    readonly IngestionPipeline pipeline;
    readonly Watchdog watchdog;
    TransportInfrastructure? transportInfrastructure;
    IMessageReceiver? messageReceiver;
    IMessageDispatcher? messageDispatcher;
    string errorQueueAddress = string.Empty;
    bool receiveStopped;
    volatile bool hasStarted;
}
