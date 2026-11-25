using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Domain;

namespace Orient.Admin.Controllers;

/// <summary>
/// Streams evidence files from IEvidenceStorage after permission + data-scope checks. Never served as static files.
/// Responses are inline, no-store and nosniff; every view is written to AppDataAccessLog.
/// </summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.EvidenceView)]
public sealed class EvidenceController(Db db, IScopeResolver scopes, IEvidenceStorage storage, DataAccessLogger accessLog) : Controller
{
    private static readonly HashSet<string> InlineTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/jpeg", "image/png", "application/pdf" };

    private sealed class Row
    {
        public Guid EvidenceID { get; set; }
        public int EmployeeID { get; set; }
        public byte OwnerType { get; set; }
        public Guid OwnerID { get; set; }
        public byte Kind { get; set; }
        public string ContentType { get; set; } = "";
        public string? StoragePath { get; set; }
        public DateTime? ReceivedUtc { get; set; }
        public byte RetentionStatus { get; set; }
        public byte ArchiveState { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> View(Guid id, CancellationToken ct)
    {
        Row? row;
        using (var cn = await db.OpenAsync(ct))
            row = await cn.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
                "SELECT EvidenceID, EmployeeID, OwnerType, OwnerID, Kind, ContentType, StoragePath, ReceivedUtc, RetentionStatus, ArchiveState FROM dbo.AppEvidence WHERE EvidenceID = @id",
                new { id }, cancellationToken: ct));
        if (row is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(row.EmployeeID, ct)) return Forbid();
        if (row.ReceivedUtc is null || row.RetentionStatus == 2) return NotFound();
        // Offloaded to the office archive (ArchiveState 2) or awaiting restore (3): the file is not on this server.
        // Show an inline placeholder so the page degrades gracefully instead of a broken image.
        if (row.ArchiveState is 2 or 3)
        {
            Response.Headers.CacheControl = "no-store, private";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(ArchivedPlaceholderSvg(row.ArchiveState == 3), "image/svg+xml");
        }
        if (string.IsNullOrEmpty(row.StoragePath) || !storage.Exists(row.StoragePath))
            return NotFound();

        await accessLog.LogAsync("Evidence", row.EmployeeID, "AppEvidence", row.EvidenceID.ToString(),
            $"kind={(EvidenceKind)row.Kind}; owner={(OwnerType)row.OwnerType}:{row.OwnerID}", ct);

        var inline = InlineTypes.Contains(row.ContentType);
        var type = inline ? row.ContentType : "application/octet-stream";
        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        var ext = type switch { "image/png" => ".png", "application/pdf" => ".pdf", "image/jpeg" => ".jpg", _ => ".bin" };
        Response.Headers.ContentDisposition = $"{(inline ? "inline" : "attachment")}; filename=\"evidence-{row.EvidenceID:N}{ext}\"";
        return File(storage.OpenRead(row.StoragePath), type);
    }

    private static byte[] ArchivedPlaceholderSvg(bool restoreRequested)
    {
        var line2 = restoreRequested ? "Restore requested — pending agent" : "Use Archive → Request restore";
        var svg =
            "<svg xmlns='http://www.w3.org/2000/svg' width='320' height='240' viewBox='0 0 320 240' role='img' aria-label='Archived to office'>" +
            "<rect width='320' height='240' fill='#eef2f7'/>" +
            "<rect x='0.5' y='0.5' width='319' height='239' fill='none' stroke='#cdd8e3'/>" +
            "<g fill='#5a6672' font-family='Segoe UI, Arial, sans-serif' text-anchor='middle'>" +
            "<text x='160' y='96' font-size='44'>\U0001F5C4</text>" +
            "<text x='160' y='140' font-size='16' font-weight='600' fill='#1a2733'>Archived to office</text>" +
            $"<text x='160' y='166' font-size='12'>{line2}</text>" +
            "</g></svg>";
        return System.Text.Encoding.UTF8.GetBytes(svg);
    }
}
