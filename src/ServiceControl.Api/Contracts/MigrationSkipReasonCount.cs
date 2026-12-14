#nullable enable
namespace ServiceControl.Api.Contracts;

/// <summary>How many rows one reason skipped, whether the loss matters, and whether a retry can fix it.</summary>
public class MigrationSkipReasonCount
{
    /// <summary>
    /// The reason's name in camel case, such as <c>blankGroupComment</c>.
    /// </summary>
    public required string Reason { get; set; }

    public long Count { get; set; }

    /// <summary>Whether the running product would have dropped the row anyway, which makes the skip no loss.</summary>
    public bool Benign { get; set; }

    /// <summary>Whether no retry can fix a row skipped for this reason.</summary>
    public bool Permanent { get; set; }
}
