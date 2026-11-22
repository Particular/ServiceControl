namespace ServiceControl.MultiInstance.AcceptanceTests.TestSupport
{
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Federation.Configuration;
    using ServiceControl.Federation.Routing;

    /// <summary>
    /// The <c>instance_id</c> values the federated API gives rows, which route a body or retry request back to the instance.
    /// </summary>
    static class FederatedInstanceIds
    {
        /// <summary>
        /// The hosting primary answers from its own store, so its rows name no instance of their own.
        /// </summary>
        public static string OfPrimary => InstanceIdCodec.Encode(Settings.LocalMemberKey, null);

        public static string OfAudit(string rootUrl) => InstanceIdCodec.Encode(FederationSettings.AuditMember($"{rootUrl.TrimEnd('/')}/api/").Key, null);
    }
}
