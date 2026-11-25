using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;

namespace Orient.Admin.Controllers;

public sealed class RolesViewModel
{
    public IReadOnlyList<RoleForm> Roles { get; init; } = Array.Empty<RoleForm>();
    /// <summary>Role permissions from AccessControlService.GetRolesAsync (code sets per role id).</summary>
    public IReadOnlyDictionary<int, IReadOnlySet<string>> Matrix { get; init; } = new Dictionary<int, IReadOnlySet<string>>();
    public IReadOnlySet<string> CallerPermissions { get; init; } = new HashSet<string>();
    public bool CallerIsSuperAdmin { get; init; }
}

/// <summary>
/// Roles CRUD and the role × permission matrix over every code of <see cref="PermissionRegistry"/> grouped by module (role.manage).
/// The matrix is saved per changed role through <see cref="AccessControlService.UpdateRolePermissionsAsync"/> (reason mandatory,
/// subset rule, SuperAdmin protection, AccessVersion of every holder, cache eviction, AppAuditEvent).
/// </summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.RoleManage)]
public sealed class RolesController(RoleRepository repo, RoleService service, AccessControlService access, PortalActor actor, ICurrentUser me) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var roles = await access.GetRolesAsync(caller, ct);
        return View(new RolesViewModel
        {
            Roles = await repo.RolesAsync(ct),
            Matrix = roles.Roles.ToDictionary(r => r.RoleId, r => (IReadOnlySet<string>)r.Permissions.ToHashSet(StringComparer.Ordinal)),
            CallerPermissions = caller.Permissions, CallerIsSuperAdmin = me.IsSuperAdmin
        });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        var f = id is null ? new RoleForm() : await repo.RoleAsync(id.Value, ct);
        return f is null ? NotFound() : View(f);
    }

    [HttpPost]
    public async Task<IActionResult> Save(RoleForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try { await service.SaveRoleAsync(form, ct); TempData["Success"] = $"Role {form.RoleName} saved."; return RedirectToAction(nameof(Index)); }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Edit", form);
    }

    /// <summary><paramref name="rp"/> = "roleId:permissionCode" of every checked cell.</summary>
    [HttpPost]
    public async Task<IActionResult> SaveMatrix(List<string>? rp, string? reason, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var wanted = new Dictionary<int, HashSet<string>>();
        foreach (var s in rp ?? new List<string>())
        {
            var i = s.IndexOf(':');
            if (i <= 0 || !int.TryParse(s[..i], out var roleId)) continue;
            var code = s[(i + 1)..].Trim();
            if (!PermissionRegistry.IsKnown(code)) continue;
            (wanted.TryGetValue(roleId, out var set) ? set : wanted[roleId] = new HashSet<string>(StringComparer.Ordinal)).Add(code);
        }
        var changed = new List<string>();
        var errors = new List<string>();
        try
        {
            var current = await access.GetRolesAsync(caller, ct);
            foreach (var role in current.Roles)
            {
                var want = wanted.TryGetValue(role.RoleId, out var w) ? w : new HashSet<string>(StringComparer.Ordinal);
                // codes outside the registry stay untouched
                foreach (var legacy in role.Permissions.Where(c => !PermissionRegistry.IsKnown(c))) want.Add(legacy);
                if (want.SetEquals(role.Permissions)) continue;
                try
                {
                    await access.UpdateRolePermissionsAsync(caller, role.RoleId, new UpdateRolePermissionsRequest { Permissions = want.ToList(), Reason = reason ?? "" }, ct);
                    changed.Add(role.RoleName);
                }
                catch (OrientApiException ex) { errors.Add($"{role.RoleName}: {ex.Describe()}"); }
            }
        }
        catch (OrientApiException ex) { errors.Add(ex.Describe()); }
        if (changed.Count > 0) TempData["Success"] = $"Permissions updated for {string.Join(", ", changed)}. Effective immediately in the portal and within 30 seconds in the app/API.";
        else if (errors.Count == 0) TempData["Success"] = "No changes.";
        if (errors.Count > 0) TempData["Error"] = string.Join(" | ", errors);
        return RedirectToAction(nameof(Index));
    }
}
