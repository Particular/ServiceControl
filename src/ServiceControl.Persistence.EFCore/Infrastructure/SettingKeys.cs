namespace ServiceControl.Persistence.EFCore.Infrastructure;

// All keys of the shared settings table are listed here so that the keyspace stays visible in one place.
static class SettingKeys
{
    public const string TrialEndDate = "TrialEndDate";
    public const string BrokerMetadata = "BrokerMetadata";
    public const string AuditServiceMetadata = "AuditServiceMetadata";
    public const string AuditEnvironmentMetadata = "AuditEnvironmentMetadata";
    public const string ReportMasks = "ReportMasks";
    public const string LicensedEndpointDetails = "LicensedEndpointDetails";
    public const string LicensedEndpointDetailsAmendment = "LicensedEndpointDetailsAmendment";
    public const string NotificationEmails = "NotificationEmails";
    // Written the first time a host starts on a database a migration has already written to. Once it is set,
    // going back to RavenDB loses everything ServiceControl has written here since.
    public const string MigrationHostOpenedOnTarget = "Migration/HostOpenedOnTarget";
    // Holds the UTC time an operator asked, and is absent, not false, when nothing is asked.
    public const string MigrationBackgroundCopyCancelRequested = "Migration/BackgroundCopyCancelRequested";
    // Holds the UTC time an operator acknowledged the finished background copy, and is absent until then.
    public const string MigrationAcknowledged = "Migration/Acknowledged";
}
