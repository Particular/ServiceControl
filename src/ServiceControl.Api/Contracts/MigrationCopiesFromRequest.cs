#nullable enable
namespace ServiceControl.Api.Contracts;

using System;

/// <summary>Request body for <c>PUT /api/migration/categories/{categoryId}/copies-from</c>.</summary>
public class MigrationCopiesFromRequest
{
    /// <summary>
    /// The oldest instant to copy, in UTC. Null copies every row RavenDB still holds, which only a category without a
    /// retention period accepts. The property is required, so an empty body never means no lower bound.
    /// </summary>
    public required DateTime? CopiesFrom { get; set; }
}
