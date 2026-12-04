using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FocusTime.Api.Modules.ClientUpdates;

[ApiController, AllowAnonymous, ClientUpdateEndpoint, Route("api/v1/client-updates")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ClientUpdatesController(PublishedUpdateCatalog catalog, ICosUpdateSigner signer) : ControllerBase
{
    [HttpGet("latest"), EnableRateLimiting("client-update-check")]
    public async Task<ActionResult<UpdateIndex>> Latest(CancellationToken cancellationToken,
        [FromQuery] string platform = "win-x64", [FromQuery] string channel = "stable")
    {
        ValidateTarget(platform, channel);
        return await catalog.LatestAsync(cancellationToken);
    }

    [HttpPost("download-url"), EnableRateLimiting("client-update-download")]
    public async Task<ActionResult<UpdateDownloadLink>> DownloadUrl(UpdateDownloadRequest request,
        CancellationToken cancellationToken)
    {
        ValidateTarget(request.Platform, request.Channel);
        await catalog.DemandFileAsync(request.Download, cancellationToken);
        return signer.Sign(request.Download);
    }

    private static void ValidateTarget(string platform, string channel)
    {
        if (platform != "win-x64" || channel != "stable") throw UpdateStorage.InvalidRequest();
    }
}
