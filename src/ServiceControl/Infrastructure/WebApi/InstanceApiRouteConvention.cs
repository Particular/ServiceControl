namespace ServiceControl.Infrastructure.WebApi
{
    using System;
    using System.Linq;
    using Microsoft.AspNetCore.Mvc.ApplicationModels;

    /// <summary>
    /// Moves every controller route under <c>api/</c> to <c>api/instance/</c>, so the federated API can
    /// answer <c>/api/</c> while the federation reaches this instance's own API in process.
    /// </summary>
    class InstanceApiRouteConvention : IApplicationModelConvention
    {
        public const string InstanceApiPath = "/api/instance/";

        public void Apply(ApplicationModel application)
        {
            var selectors = application.Controllers
                .SelectMany(controller => controller.Selectors.Concat(controller.Actions.SelectMany(action => action.Selectors)));

            foreach (var route in selectors.Select(selector => selector.AttributeRouteModel).OfType<AttributeRouteModel>())
            {
                route.Template = Moved(route.Template);
            }
        }

        static string Moved(string template)
        {
            if (template == null)
            {
                return null;
            }

            var root = template.StartsWith("~/", StringComparison.Ordinal) ? "~/" : template.StartsWith('/') ? "/" : "";
            var relative = template[root.Length..];
            if (relative.Equals("api", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            {
                return root + "api/instance" + relative[3..];
            }

            return template;
        }
    }
}
