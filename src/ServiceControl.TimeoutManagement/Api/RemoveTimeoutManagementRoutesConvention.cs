namespace ServiceControl.TimeoutManagement.Api;

using System.Linq;
using Microsoft.AspNetCore.Mvc.ApplicationModels;

/// <summary>
/// Removes the component's controllers from a host where the component is inactive. Controllers are found by assembly, so without this
/// the routes would answer, without the services behind them. An absent <c>/api/timeouts/protocol</c> tells ServicePulse the component is not there.
/// </summary>
public sealed class RemoveTimeoutManagementRoutesConvention : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        var assembly = typeof(TimeoutsController).Assembly;

        foreach (var controller in application.Controllers.Where(c => c.ControllerType.Assembly == assembly).ToList())
        {
            application.Controllers.Remove(controller);
        }
    }
}
