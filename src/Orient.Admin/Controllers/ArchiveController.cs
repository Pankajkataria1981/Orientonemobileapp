using System.Data;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class ArchiveStatus
{
    public int OnServer { get; init; }
    public int ArchivedConfirmed { get; init; }
    public int Offloaded { get; init; }
    public int RestoreRequested { get; init; }
    public int Restored { get; init; }
    public DateTime? LastAgentContactUtc { get; init; }
    public long OffloadedBytes { get; init; }
}

public sealed class ArchiveItem
{
    public Guid EvidenceID { get; init; }
    public byte ArchiveState { get; init; }
    public byte Kind { get; init; }
    public byte OwnerType { get; init; }
    public DateTime CapturedUtc { get; init; }
    public DateTime? OffloadedUtc { get; init; }
    public DateTime? RestoreRequestedUtc { get; init; }
    public string EmployeeName { get; init; } = "";
}

public sealed class ArchiveIndexViewModel
{
    public ArchiveStatus Status { get; init; } = new();
    public IReadOnlyList<ArchiveItem> Items { get; init; } = Array.Empty<ArchiveItem>();
}

/// <summary>
/// Office photo-archive dashboard (Option B offload): how many evidence files are on the server / confirmed by the office /
/// offloaded, and a list of offloaded photos an admin can request back from the archive agent.
/// </summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.SettingsManage)]
public sealed class ArchiveController(Db db, PortalAudit audit) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var status = await cn.QuerySingleAsync<ArchiveStatus>(new CommandDefinition("dbo.usp_Archive_Status",
            commandType: CommandType.StoredProcedure, cancellationToken: ct));
        var items = (await cn.QueryAsync<ArchiveItem>(new CommandDefinition("""
            SELECT TOP (200) ev.EvidenceID, ev.ArchiveState, ev.Kind, ev.OwnerType, ev.CapturedUtc, ev.OffloadedUtc, ev.RestoreRequestedUtc,
                   e.FullName AS EmployeeName
            FROM dbo.AppEvidence AS ev JOIN dbo.AppEmployee AS e ON e.EmployeeID = ev.EmployeeID
            WHERE ev.ArchiveState IN (2, 3)
            ORDER BY CASE WHEN ev.ArchiveState = 3 THEN 0 ELSE 1 END, ev.RestoreRequestedUtc DESC, ev.OffloadedUtc DESC
            """, cancellationToken: ct))).ToList();
        return View(new ArchiveIndexViewModel { Status = status, Items = items });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestRestore(Guid id, CancellationToken ct)
    {
        int n;
        using (var cn = await db.OpenAsync(ct))
            n = await cn.QuerySingleAsync<int>(new CommandDefinition("dbo.usp_Archive_RequestRestore", new { EvidenceID = id },
                commandType: CommandType.StoredProcedure, cancellationToken: ct));
        if (n > 0)
        {
            await audit.WriteAsync("EvidenceRestoreRequested", "AppEvidence", id, null, new { ArchiveState = 3 }, ct);
            TempData["Success"] = "Restore requested. The office archive agent will push the photo back shortly.";
        }
        else
        {
            TempData["Error"] = "That photo is not in an offloaded state (it may already be on the server or awaiting restore).";
        }
        return RedirectToAction(nameof(Index));
    }
}
