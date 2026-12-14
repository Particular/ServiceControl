namespace ServiceControl.TimeoutManagement;

using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.Infrastructure.WebApi;

static class TimeoutManagementApiExtensions
{
    /// <summary>The API of a host that serves the timeout component and nothing else.</summary>
    public static void AddTimeoutManagementApi(this IHostApplicationBuilder builder, CorsSettings corsSettings)
    {
        builder.Services.AddCors(options => options.AddDefaultPolicy(Cors.GetDefaultPolicy(corsSettings)));
        builder.Services.AddResponseCompression();
        // The primary registers it in AddServiceControl; this host serves the audited timeout actions without that.
        builder.Services.AddSingleton<IMessageActionAuditLog, MessageActionAuditLog>();

        var controllers = builder.Services.AddControllers(options => options.Filters.Add<XParticularVersionHttpHandler>());
        controllers.AddApplicationPart(typeof(TimeoutManagementSettings).Assembly);
        controllers.AddApplicationPart(typeof(ServiceControl.Hosting.Auth.MyRoutesController).Assembly);
        controllers.AddJsonOptions(options => options.JsonSerializerOptions.CustomizeDefaults());
    }

    internal static Assembly ComponentAssembly => typeof(TimeoutManagementSettings).Assembly;
}
