namespace TestingTool.ContainerSmokeTests;

using TestingTool.Smoke;

static class SmokeCheckSelection
{
    const string AuditLargeBodyId = "audit-large-body";

    const string AuditLargeBodySkipReason =
        "Skipping smoke check 'audit-large-body': RavenDB audit storage discards bodies above its configured size limit.";

    public static string? FindSkipReason(ContainerTestSettings settings) =>
        string.Equals(settings.AuditStorageType, "RavenDB", StringComparison.OrdinalIgnoreCase) ? AuditLargeBodySkipReason : null;

    public static IReadOnlyList<SmokeCheck> Select(IReadOnlyList<SmokeCheck> checks, ContainerTestSettings settings) =>
        FindSkipReason(settings) is null ? checks : [.. checks.Where(c => c.Id != AuditLargeBodyId)];
}
