namespace ServiceControl.Transport.Tests;

using System;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Transports;
using Transports.GooglePubSub;

class TransportTestsConfiguration
{
    public string ConnectionString { get; private set; }

    public ITransportCustomization TransportCustomization { get; private set; }

    public Task Configure(CancellationToken cancellationToken = default)
    {
        TransportCustomization = new GooglePubSubTransportCustomization();
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringKey)
                               ?? Environment.GetEnvironmentVariable(ConnectionStringKey.ToUpperInvariant()); // Env keys are case sensitive, POSIX is all uppercase

        if (string.IsNullOrEmpty(connectionString))
        {
            throw new Exception($"Environment variable {ConnectionStringKey} is required for Google Pub/Sub transport tests to run");
        }

        ConnectionString = WithFixturePrefix(connectionString);

        return Task.CompletedTask;
    }

    public Task Cleanup(CancellationToken cancellationToken = default) => Task.CompletedTask;

    // Fixtures run in parallel and share fixed names such as TransportTestDispatcher, so each gets its own segment
    // below the configured prefix. The configured prefix stays a leading substring, so the CI cleanup still finds everything.
    static string WithFixturePrefix(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        var prefix = builder.TryGetValue(ResourceNamePrefixKey, out var configured) ? (string)configured : "";
        builder[ResourceNamePrefixKey] = $"{(prefix.Length == 0 ? "t" : prefix)}{FixtureToken()}-";
        return builder.ConnectionString;
    }

    static string FixtureToken()
    {
        var className = TestContext.CurrentContext.Test.ClassName
                        ?? throw new InvalidOperationException("The fixture prefix depends on the running fixture and can only be resolved while a test is running.");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(className)).AsSpan(0, 4));
    }

    const string ResourceNamePrefixKey = "ResourceNamePrefix";
    static readonly string ConnectionStringKey = "ServiceControl_TransportTests_GooglePubSub_ConnectionString";
}