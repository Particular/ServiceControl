namespace ServiceControl.Operations
{
    using System;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Federation.Members;
    using NServiceBus.CustomChecks;

    /// <summary>
    /// Reports the federated instances that the federation's health probes cannot reach.
    /// </summary>
    class CheckRemotes(MemberRegistry registry) : CustomCheck("ServiceControl Remotes", "Health", TimeSpan.FromSeconds(30))
    {
        public override Task<CheckResult> PerformCheck(CancellationToken cancellationToken = default)
        {
            var unavailable = registry.All
                .Where(member => !member.IsLocal)
                .SelectMany(member => Enum.GetValues<Surface>().Where(surface => member.Serves(surface) && member.IsUnavailable(surface)).Select(surface => member.BaseUri(surface)))
                .Select(baseUri => $"The remote instance at '{baseUri}' doesn't seem to be available.")
                .ToList();

            return Task.FromResult(unavailable.Count == 0 ? CheckResult.Pass : CheckResult.Failed(string.Join(Environment.NewLine, unavailable)));
        }
    }
}
