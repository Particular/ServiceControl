namespace ServiceControl.TimeoutManagement.Tests;

using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using NUnit.Framework;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.TimeoutManagement.Api;

[TestFixture]
class TimeoutsAuthorizationTests
{
    static MethodInfo[] Actions() => typeof(TimeoutsController).Assembly.GetTypes()
        .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        .Where(m => m.GetCustomAttributes<RouteAttribute>().Any())
        .ToArray();

    [Test]
    public void Every_action_names_a_known_permission_and_gets_need_view_while_posts_need_manage()
    {
        var actions = Actions();
        Assert.That(actions, Is.Not.Empty);

        Assert.Multiple(() =>
        {
            foreach (var action in actions)
            {
                var policy = action.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
                var isPost = action.GetCustomAttributes<HttpMethodAttribute>().Any(a => a.HttpMethods.Contains("POST"));

                Assert.That(policy, Is.Not.Null, $"{action.DeclaringType.Name}.{action.Name} has no permission");
                Assert.That(Permissions.All, Does.Contain(policy));
                Assert.That(policy, Is.EqualTo(isPost ? Permissions.TimeoutsManage : Permissions.TimeoutsView), $"{action.Name}");
            }
        });
    }
}
