using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Orient.API.Hosting;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Infrastructure.Services;

namespace Orient.API.Controllers;

/// <summary>
/// Office archive agent endpoints (Option B photo offload). Authenticated by the ArchiveAgent API key, NOT a user token,
/// and the ArchiveAgent policy carries no mobile-device requirement. Disabled entirely unless ArchiveAgent:ApiKeyHash is set.
/// </summary>
[ApiController, Produces("application/json")]
[Authorize(AuthenticationSchemes = ArchiveAgentDefaults.Scheme, Policy = ArchiveAgentDefaults.Policy)]
public sealed class ArchiveController(ArchiveService service) : ControllerBase
{
    /// <summary>Evidence files this server holds that the office has not yet confirmed. Keyset-paged by afterRowNo (0 to start).</summary>
    [HttpGet(ApiRoutes.Archive.Pending)]
    public Task<ArchivePendingResponse> Pending([FromQuery] long afterRowNo = 0, [FromQuery] int take = 500, CancellationToken ct = default)
        => service.ListPendingAsync(afterRowNo, take, ct);

    /// <summary>Streams one evidence file for the agent to copy and checksum.</summary>
    [HttpGet(ApiRoutes.Archive.File)]
    public async Task<IActionResult> File(Guid evidenceId, CancellationToken ct)
    {
        var f = await service.OpenForArchiveAsync(evidenceId, ct);
        if (f is null) return NotFound();
        Response.Headers["X-Content-SHA256"] = f.Sha256;
        return base.File(f.Content, f.ContentType);
    }

    /// <summary>The agent reports evidence it has stored and re-verified. Only checksum-matched items are accepted.</summary>
    [HttpPost(ApiRoutes.Archive.Confirm)]
    public Task<ArchiveConfirmResponse> Confirm([FromBody] ArchiveConfirmRequest request, CancellationToken ct)
        => service.ConfirmAsync(request ?? new ArchiveConfirmRequest(), ct);

    /// <summary>Offloaded files an admin asked to see again; the agent must push each back via PUT archive/restore/{id}.</summary>
    [HttpGet(ApiRoutes.Archive.RestoreRequests)]
    public Task<ArchiveRestoreResponse> RestoreRequests([FromQuery] int take = 200, CancellationToken ct = default)
        => service.ListRestoreRequestsAsync(take, ct);

    /// <summary>Agent pushes an offloaded file back to this server (multipart/form-data, field "file").</summary>
    [HttpPut(ApiRoutes.Archive.Restore), DisableRequestSizeLimit, RequestFormLimits(MultipartBodyLengthLimit = 64L * 1024 * 1024)]
    public async Task<ArchiveRestoreResult> Restore(Guid evidenceId, CancellationToken ct)
    {
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = 64L * 1024 * 1024 + 1024 * 1024;
        if (!Request.HasFormContentType) throw OrientApiException.Validation("file", "multipart/form-data with a 'file' field is required.");
        var form = await Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault(f => string.Equals(f.Name, "file", StringComparison.OrdinalIgnoreCase))
                   ?? throw OrientApiException.Validation("file", "The 'file' field is required.");
        await using var stream = file.OpenReadStream();
        return await service.RestoreAsync(evidenceId, stream, ct);
    }
}
