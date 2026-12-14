#nullable enable
namespace ServiceControl.Api.Contracts;

using System;

/// <summary>Request body for <c>POST /api/migration/categories/{categoryId}/start</c>. The body can be left out.</summary>
public class MigrationStartRequest
{
    /// <summary>
    /// The oldest instant a category with a <see cref="MigrationCategoryStatus.CopyRange"/> copies, in UTC. Absent starts it
    /// from <see cref="MigrationCopyRange.Earliest"/>. A category without a copy range copies every row and refuses a date.
    /// </summary>
    public DateTime? CopiesFrom { get; set; }
}
