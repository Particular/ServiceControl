namespace ServiceControl.TimeoutManagement.Api;

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.TimeoutManagement.Protocol;

/// <summary>
/// Answers which protocols the component speaks. ServicePulse shows the timeouts pages only when this route exists,
/// so the route answers whenever the component is active, with or without storage.
/// </summary>
[ApiController]
[Route("api")]
public class ProtocolController : ControllerBase
{
    [Authorize(Policy = Permissions.TimeoutsView)]
    [HttpGet]
    [Route("timeouts/protocol")]
    public ProtocolsResponse Get() => new([new ProtocolEntry(SagaTimeoutsProtocol.Name, SupportedVersions())]);

    static string[] SupportedVersions()
    {
        var versions = new string[SagaTimeoutsProtocol.Latest.Minor + 1];
        for (var minor = 0; minor < versions.Length; minor++)
        {
            versions[minor] = new ProtocolVersion(SagaTimeoutsProtocol.Latest.Major, minor).ToString();
        }

        return versions;
    }
}

public sealed record ProtocolsResponse([property: JsonPropertyName("protocols")] ProtocolEntry[] Protocols);

public sealed record ProtocolEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("versions")] string[] Versions);
