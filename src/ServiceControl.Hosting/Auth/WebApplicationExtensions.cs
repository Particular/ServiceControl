namespace ServiceControl.Hosting.Auth
{
    using Microsoft.AspNetCore.Builder;

    public static class WebApplicationExtensions
    {
        public static void UseServiceControlAuthentication(this WebApplication app, bool authenticationEnabled = false)
        {
            if (authenticationEnabled)
            {
                app.UseAuthentication();
            }

            // Explicit even without authentication: WebApplication would otherwise add it in front of the
            // application's middleware, which a request re-entering the pipeline (the federation's local member) skips.
            app.UseAuthorization();
        }
    }
}
