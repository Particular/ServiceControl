#nullable enable
namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Raven.Client;
using Raven.Client.Documents.Commands;
using ServiceControl.MessageFailures;
using ServiceControl.Operations;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.Recoverability.Editing;

/// <summary>
/// Turns the failed message documents RavenDB streams into migration rows.
/// </summary>
class FailedMessageStream(RavenReadOnlySourceLifecycle lifecycle)
{
    /// <summary>
    /// Builds the function that turns each streamed failed message into a row, or null for a message the category does not copy.
    /// With <paramref name="statesExpiry" />, each row also carries <see cref="MigrationMetadataKeys.ExpiresAt" />.
    /// </summary>
    public Func<StreamResult<FailedMessage>, MigrationRow?> Project(IReadOnlyCollection<FailedMessageStatus> statuses, DateTime? recentErrorsFrom = null, DateTime? copiesFrom = null, bool statesExpiry = false) =>
        result =>
        {
            var status = result.Document.Status;

            if (!CopiedStatuses.Contains(status))
            {
                throw new InvalidOperationException($"The failed message document '{result.Id}' has the status value {(int)status}, which no failed message category copies, so it would be left behind without a skip to show for it.");
            }

            if (!IsSelected(result, statuses, recentErrorsFrom) || !IsModifiedFrom(result, copiesFrom))
            {
                return null;
            }

            RestoreMetadataTypes(result.Document);

            var retentionPeriod = lifecycle.Settings.ErrorRetentionPeriod;
            var expires = ReadMetadataDate(result, Constants.Documents.Metadata.Expires);
            var statusChangedAt = StatusChangedAt(result.Document, expires, retentionPeriod);
            var metadata = new Dictionary<string, object?>
            {
                [MigrationMetadataKeys.StatusChangedAt] = statusChangedAt,
                [MigrationMetadataKeys.LastModified] = ReadMetadataDate(result, Constants.Documents.Metadata.LastModified)
            };

            if (status is FailedMessageStatus.Archived or FailedMessageStatus.Resolved && expires is null)
            {
                metadata[MigrationMetadataKeys.StatusChangedAtFromLastAttempt] = true;
            }

            if (statesExpiry && statusChangedAt is { } changedAt)
            {
                metadata[MigrationMetadataKeys.ExpiresAt] = changedAt + retentionPeriod;
            }

            return new MigrationRow(result.Id, result.Document, metadata);
        };

    /// <summary>
    /// Whether a message has one of <paramref name="statuses" />, or was last modified at or after <paramref name="recentErrorsFrom" />
    /// whatever its status. A message with no last-modified time counts as recent, so it reaches the writer and fails there by name instead of going missing.
    /// </summary>
    public static bool IsSelected(StreamResult<FailedMessage> result, IReadOnlyCollection<FailedMessageStatus> statuses, DateTime? recentErrorsFrom) =>
        statuses.Contains(result.Document.Status)
        || (recentErrorsFrom is { } from && IsModifiedFrom(result, from));

    // A message with no last-modified time counts as modified, for the same reason IsSelected counts it as recent.
    static bool IsModifiedFrom(StreamResult<FailedMessage> result, DateTime? from) =>
        from is not { } start || ReadMetadataDate(result, Constants.Documents.Metadata.LastModified) is not { } modified || modified >= start;

    /// <summary>
    /// Every status some failed message category copies.
    /// </summary>
    public static readonly FailedMessageStatus[] CopiedStatuses =
        [.. MigrationCategoryRegistry.RetryIssuedStatuses, .. MigrationCategoryRegistry.UnresolvedStatuses, .. MigrationCategoryRegistry.ArchivedAndResolvedStatuses];

    /// <summary>
    /// The cursor of a batch from <see cref="ClaimHolders" />, which follows the id of the last retry claim document it walked. It cannot be a
    /// message id, so a resume tells the retry-issued messages apart from the claim holders that come after them.
    /// </summary>
    public const string ClaimHolderCursorPrefix = "claim-holder:";

    /// <summary>
    /// Reads the messages that hold a retry claim and that the status phase did not read, which are neither retry-issued nor recent as
    /// <paramref name="recentErrorsFrom" /> says, whatever their status, after the claim document id in
    /// <paramref name="resumeAfter" />, each row carrying <see cref="MigrationMetadataKeys.RetryClaimHeld" /> as true. The claim documents
    /// stream in id order through <see cref="RavenDocumentStream.ByPrefix{TDocument}" />, so memory stays bounded by the batch size.
    /// A claim whose message is gone makes no row. Every batch's cursor is <see cref="ClaimHolderCursorPrefix" /> and the last claim document id it walked.
    /// Each resolved message says whether RavenDB holds an edit lock for it, through <see cref="MarkEditLocks" />.
    /// </summary>
    public async IAsyncEnumerable<MigrationBatch> ClaimHolders(string categoryId, string? resumeAfter, int batchSize, DateTime? recentErrorsFrom, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var claimPrefix = RetryDocumentDataStore.MakeFailedMessageRetriesDocumentId("");
        var project = Project(CopiedStatuses);

        // The claim document stands in as the row so the stream can batch it; the message it names replaces it below.
        await foreach (var claims in RavenDocumentStream.ByPrefix<FailedMessageRetry>(
            lifecycle, categoryId, lifecycle.Settings.DatabaseName, claimPrefix, resumeAfter, batchSize, RavenDocumentStream.MaxDocumentsWalkedPerBatch,
            result => new MigrationRow(result.Id, result.Document, new Dictionary<string, object?>()), cancellationToken: cancellationToken))
        {
            string[] messageIds = [.. claims.Rows.Select(claim => FailedMessageIdGenerator.MakeDocumentId(claim.SourceId[claimPrefix.Length..]))];
            var found = new Dictionary<string, MigrationRow>(StringComparer.OrdinalIgnoreCase);

            if (messageIds.Length > 0)
            {
                using var session = lifecycle.OpenSession(lifecycle.Settings.DatabaseName);

                // Queried by id on the collection, which builds no index. A load would not do, because a session that does not track cannot hand back the document's metadata.
                var query = session.Advanced.AsyncDocumentQuery<FailedMessage>(collectionName: FailedMessageIdGenerator.CollectionName).WhereIn("id()", messageIds.Cast<object>());
                await using var results = await session.Advanced.StreamAsync(query, cancellationToken);

                // The metadata is valid only while the stream is on its result, so each result becomes a row as it arrives.
                while (await results.MoveNextAsync())
                {
                    // A retry-issued or recent message is already in the batches before these, with its claim resolved.
                    if (!IsSelected(results.Current, MigrationCategoryRegistry.RetryIssuedStatuses, recentErrorsFrom))
                    {
                        var row = project(results.Current)!;
                        found[results.Current.Id] = row with { Metadata = new Dictionary<string, object?>(row.Metadata) { [MigrationMetadataKeys.RetryClaimHeld] = true } };
                    }
                }
            }

            // A claim can outlive its message, which then has no row.
            yield return await MarkEditLocks(new MigrationBatch([.. messageIds.Where(found.ContainsKey).Select(id => found[id])], ClaimHolderCursorPrefix + claims.Cursor), cancellationToken);
        }
    }

    /// <summary>
    /// Returns the batch with every row carrying <see cref="MigrationMetadataKeys.RetryClaimHeld" />, true when
    /// RavenDB still holds a retry claim for the message. It looks up every claim in the batch with one request, and returns an
    /// empty batch as it is.
    /// </summary>
    public async Task<MigrationBatch> ResolveRetryClaims(MigrationBatch batch, CancellationToken cancellationToken = default)
    {
        string[] claimIds = [.. batch.Rows.Select(ClaimId)];

        if (claimIds.Length == 0)
        {
            return batch;
        }

        using var session = lifecycle.OpenSession(lifecycle.Settings.DatabaseName);

        var claims = await session.LoadAsync<FailedMessageRetry>(claimIds.Distinct(StringComparer.OrdinalIgnoreCase), cancellationToken);
        var held = claims.Where(claim => claim.Value is not null).Select(claim => claim.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return batch with
        {
            Rows = [.. batch.Rows.Select(row => row with { Metadata = new Dictionary<string, object?>(row.Metadata) { [MigrationMetadataKeys.RetryClaimHeld] = held.Contains(ClaimId(row)) } })]
        };
    }

    /// <summary>
    /// Returns the batch with <see cref="MigrationMetadataKeys.EditLockNotCopied" /> set to true on every resolved message RavenDB holds
    /// an edit lock for. It looks up every lock in the batch with one request, and makes none when the batch has no resolved message.
    /// </summary>
    public async Task<MigrationBatch> MarkEditLocks(MigrationBatch batch, CancellationToken cancellationToken = default)
    {
        // Only resolved messages are looked up, because RavenDB stores the lock in the same save that marks the message Resolved.
        string[] lockIds = [.. batch.Rows.Where(row => ((FailedMessage)row.Document).Status == FailedMessageStatus.Resolved).Select(EditLockId)];

        if (lockIds.Length == 0)
        {
            return batch;
        }

        using var session = lifecycle.OpenSession(lifecycle.Settings.DatabaseName);

        var locks = await session.LoadAsync<FailedMessageEdit>(lockIds, cancellationToken);
        var held = locks.Where(editLock => editLock.Value is not null).Select(editLock => editLock.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return batch with
        {
            Rows = [.. batch.Rows.Select(row => held.Contains(EditLockId(row)) ? row with { Metadata = new Dictionary<string, object?>(row.Metadata) { [MigrationMetadataKeys.EditLockNotCopied] = true } } : row)]
        };
    }

    static string EditLockId(MigrationRow row) => FailedMessageEdit.MakeDocumentId(((FailedMessage)row.Document).UniqueMessageId);

    static string ClaimId(MigrationRow row) => RetryDocumentDataStore.MakeFailedMessageRetriesDocumentId(((FailedMessage)row.Document).UniqueMessageId);

    // The translator checks TimeSent, SendingEndpoint and ReceivingEndpoint by exact type, but RavenDB can hand them back as text or untyped objects.
    // Only the newest attempt is fixed because the translator reads no other, and a TimeSent that is not a date is left as it is for the translator to skip.
    internal static void RestoreMetadataTypes(FailedMessage document)
    {
        if (document.ProcessingAttempts is not { Count: > 0 } || document.ProcessingAttempts[^1] is not { MessageMetadata: { } metadata } newest)
        {
            return;
        }

        if (metadata.GetValueOrDefault("TimeSent") is string timeSent
            && DateTime.TryParse(timeSent, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            metadata["TimeSent"] = parsed;
        }

        if (newest.Headers is not { } headers)
        {
            return;
        }

        RestoreEndpoint(metadata, "SendingEndpoint", () => MigrationEndpointDetailsParser.SendingEndpoint(headers));
        RestoreEndpoint(metadata, "ReceivingEndpoint", () => MigrationEndpointDetailsParser.ReceivingEndpoint(headers));
    }

    static void RestoreEndpoint(Dictionary<string, object> metadata, string key, Func<EndpointDetails?> parseHeaders)
    {
        if (metadata.GetValueOrDefault(key) is null or EndpointDetails)
        {
            return;
        }

        // Storing null is deliberate, because the translator reads it as no endpoint, the same as when ingestion stored none.
        metadata[key] = parseHeaders()!;
    }

    // For an archived or resolved message RavenDB stores only when it expires, so the time its status
    // changed is that expiry less the ErrorRetentionPeriod the source set it with.
    internal static DateTime? StatusChangedAt(FailedMessage document, DateTime? expires, TimeSpan sourceErrorRetentionPeriod)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceErrorRetentionPeriod, TimeSpan.Zero, "ErrorRetentionPeriod");

        return document.Status is FailedMessageStatus.Resolved or FailedMessageStatus.Archived && expires is { } deadline
            ? AsUtc(deadline) - sourceErrorRetentionPeriod
            : document.ProcessingAttempts?.Where(attempt => attempt is not null).MaxBy(attempt => attempt.AttemptedAt) is { } newest ? AsUtc(newest.AttemptedAt) : null;
    }

    // RavenDB stores times in UTC, so a time read back with no kind is already UTC and must not be shifted by the local time zone.
    static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    internal static DateTime? ReadMetadataDate<TDocument>(StreamResult<TDocument> result, string key) =>
        result.Metadata.TryGetValue(key, out var value) && value != null
            ? AsUtc(DateTime.Parse(value.ToString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
            : null;
}
