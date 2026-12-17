namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System.Threading.Tasks;
using NUnit.Framework;

[TestFixture]
class InMemoryTimeoutStoreTests : TimeoutStoreContractTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.InMemory();
}
