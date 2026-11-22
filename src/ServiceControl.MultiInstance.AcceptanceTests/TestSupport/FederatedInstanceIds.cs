namespace ServiceControl.MultiInstance.AcceptanceTests.TestSupport
{
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Federation.Configuration;
    using ServiceControl.Federation.Routing;
    using ServiceControl.Infrastructure.Settings;

    /// <summary>
    /// The <c>instance_id</c> values the federated API gives rows, which route a body or retry request back to the instance.
    /// </summary>
    static class FederatedInstanceIds
    {
        public static string OfPrimary(string rootUrl) => InstanceIdCodec.Encode(Settings.LocalMemberKey, InstanceIdGenerator.FromApiUrl(rootUrl));

        public static string OfAudit(string rootUrl) => InstanceIdCodec.Encode(FederationSettings.AuditMember($"{rootUrl.TrimEnd('/')}/api/").Key, null);
    }
}
