#nullable enable
namespace ServiceControl.Infrastructure.Tests.Auth;

using System.Linq;
using NUnit.Framework;
using ServiceControl.Infrastructure.Auth;

[TestFixture]
class RolePermissionsTests
{
    [Test]
    public void Every_permission_is_assigned_to_a_role()
    {
        var unassigned = Permissions.All
            .Except(RolePermissions.Roles[RolePermissions.Admin])
            .Order()
            .ToArray();

        Assert.That(unassigned, Is.Empty,
            $"Every permission constant must be assigned to a role group in RolePermissions. Unassigned: [{string.Join(", ", unassigned)}]");
    }

    [TestCase(RolePermissions.Reader, true, false)]
    [TestCase(RolePermissions.Writer, true, false)]
    [TestCase(RolePermissions.Admin, true, true)]
    public void Timeout_permissions_follow_the_roles(string role, bool canView, bool canManage)
    {
        Assert.Multiple(() =>
        {
            Assert.That(RolePermissions.IsGranted([role], Permissions.TimeoutsView), Is.EqualTo(canView));
            Assert.That(RolePermissions.IsGranted([role], Permissions.TimeoutsManage), Is.EqualTo(canManage));
        });
    }

    [Test]
    public void Timeout_permissions_are_in_the_catalogue_with_their_contract_values() =>
        Assert.That(Permissions.All, Is.SupersetOf(new[] { "timeouts:view", "timeouts:manage" }));
}
