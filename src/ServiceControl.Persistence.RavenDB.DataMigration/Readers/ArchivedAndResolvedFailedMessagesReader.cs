#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration.Readers;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Reads the archived and resolved failed messages, every one of them or only those last modified inside the window.
/// For one of these messages the last change is normally when it was archived or resolved. Each row says when retention removes it.
/// </summary>
sealed class ArchivedAndResolvedFailedMessagesReader(RavenReadOnlySourceLifecycle lifecycle, ILogger<ArchivedAndResolvedFailedMessagesReader> logger)
    : FailedMessageStatusReader(lifecycle, MigrationCategoryRegistry.ArchivedAndResolvedStatuses), IWindowedMigrationCategoryReader
{
    public override string CategoryId => MigrationCategoryIds.ArchivedAndResolvedFailedMessages;

    protected override bool StatesExpiry => true;

    // A row copied twice counts as already present, so a message that expired while the copy was interrupted need not stop it.
    protected override ILogger MissingCursorLogger => logger;

    public override IAsyncEnumerable<MigrationBatch> Read(string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) =>
        ReadStatuses(resumeAfter, batchSize, null, cancellationToken);

    public IAsyncEnumerable<MigrationBatch> Read(DateTime copiesFrom, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) =>
        ReadStatuses(resumeAfter, batchSize, copiesFrom, cancellationToken);

    public Task<long> Count(DateTime copiesFrom, CancellationToken cancellationToken = default) =>
        CountStatuses(copiesFrom, cancellationToken);
}
