namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System.Threading.Tasks;
using NUnit.Framework;

[TestFixture]
class InMemoryTimeoutStoreTests : TimeoutStoreContractTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.InMemory();
}

[TestFixture]
[Category("SqlServer")]
class SqlServerTimeoutStoreTests : TimeoutStoreContractTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.SqlServer();
}

[TestFixture]
[Category("PostgreSql")]
class PostgreSqlTimeoutStoreTests : TimeoutStoreContractTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.PostgreSql();
}
