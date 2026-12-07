#nullable enable
namespace ServiceControl.Api.Contracts;

using System;
using System.Collections.Generic;

/// <summary>
/// Response body for <c>GET /api/migration</c>: where the RavenDB to SQL data migration stands on this instance.
/// <see cref="Phase"/> is <see cref="MigrationPhase.None"/> on an instance with no checkpoint row, which includes
/// every RavenDB instance, so the same request answers 200 on every primary.
/// </summary>
public class MigrationStatus
{
    public MigrationPhase Phase { get; set; }

    /// <summary>When a cancel was requested and not yet carried out. Absent when none is pending.</summary>
    public DateTime? CancelRequestedAt { get; set; }

    /// <summary>When a host first opened on the SQL database. Absent before any did.</summary>
    public DateTime? HostOpenedAt { get; set; }

    public required MigrationCopierStatus Copier { get; set; }

    /// <summary>Counts over the required categories. A row under an id this build does not know counts here.</summary>
    public required MigrationCategoryCounts Required { get; set; }

    /// <summary>Counts over the optional categories, which are the ones the background copy works on.</summary>
    public required MigrationOptionalCategoryCounts Optional { get; set; }

    /// <summary>
    /// The actions on the whole background copy that its routes accept now: cancel while any optional category is left to
    /// copy or start, and again when a pending cancel stopped on an error. Each category lists its own actions.
    /// </summary>
    public List<MigrationAction> AvailableActions { get; set; } = [];

    /// <summary>
    /// One entry per checkpoint row, plus one per optional category with no row once any row exists: required by order,
    /// then optional by order, then unknown ids by name.
    /// </summary>
    public List<MigrationCategoryStatus> Categories { get; set; } = [];
}
