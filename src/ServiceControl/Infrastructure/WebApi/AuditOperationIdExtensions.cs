namespace ServiceControl.Infrastructure.WebApi;

using Microsoft.AspNetCore.Mvc;

static class AuditOperationIdExtensions
{
    public static string AuditOperationId(this ControllerBase controller) => Auth.AuditOperationId.For(controller.HttpContext?.TraceIdentifier);
}
