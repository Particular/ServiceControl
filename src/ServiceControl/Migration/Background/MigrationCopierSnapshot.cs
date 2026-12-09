#nullable enable
namespace ServiceControl.Migration;

using System;

/// <summary>
/// The copier's state at one instant, replaced whole on every change so a reader never sees half an update.
/// </summary>
/// <param name="CategoryStartedAt">When the run started copying <paramref name="CurrentCategoryId" />. Null when no category is being copied.</param>
/// <param name="ProcessedAtCategoryStart">The current category's copied, skipped and already present counts added up when the run started copying it.</param>
sealed record MigrationCopierSnapshot(
    MigrationCopierRunState RunState,
    string? CurrentCategoryId,
    DateTime? StartedAt,
    DateTime? StoppedAt,
    string? LastError,
    DateTime? CategoryStartedAt = null,
    long ProcessedAtCategoryStart = 0);
