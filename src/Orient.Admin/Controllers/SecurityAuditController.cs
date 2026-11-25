using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class SecurityAuditViewModel
{
    public AuditFilter Filter { get; init; } = new();
    public PagedList<AuditRow>? Audit { get; init; }
    public PagedList<LoginAuditRow>? Logins { get; init; }
    public PagedList<SecurityEventRow>? Events { get; init; }
    public PagedList<AccessLogRow>? Access { get; init; }
    public IReadOnlyList<string> EntityTypes { get; init; } = Array.Empty<string>();
    public ChainResult? Chain { get; init; }
}

/// <summary>Audit log viewer, hash-chain verification (usp_AppAuditLog_VerifyChain), login audit, security events and data-access log.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.AuditView)]
public sealed class SecurityAuditController(AuditRepository repo, PortalAudit audit) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] AuditFilter f, CancellationToken ct) => View(await BuildAsync(f, null, ct));

    [HttpPost]
    public async Task<IActionResult> VerifyChain(long? fromAuditId, long? toAuditId, CancellationToken ct)
    {
        var result = await repo.VerifyChainAsync(fromAuditId, toAuditId, ct);
        // The verification itself is recorded (after the check, so it does not influence the checked range).
        await audit.WriteAsync("AuditChainVerified", "AppAuditLog", null, null,
            new { result.IsValid, result.RowsChecked, result.FirstBrokenAuditID, result.Problem, result.FromAuditID, result.ToAuditID, HeadRowHash = result.HeadHex }, ct);
        return View("Index", await BuildAsync(new AuditFilter(), result, ct));
    }

    private async Task<SecurityAuditViewModel> BuildAsync(AuditFilter f, ChainResult? chain, CancellationToken ct) => new()
    {
        Filter = f, Chain = chain,
        Audit = f.Tab == "audit" ? await repo.AuditAsync(f, ct) : null,
        Logins = f.Tab == "logins" ? await repo.LoginsAsync(f, ct) : null,
        Events = f.Tab == "security" ? await repo.SecurityEventsAsync(f, ct) : null,
        Access = f.Tab == "access" ? await repo.AccessAsync(f, ct) : null,
        EntityTypes = await repo.EntityTypesAsync(ct)
    };
}
