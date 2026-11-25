using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Application.Abstractions;

namespace Orient.Admin.Services;

public sealed class SettingChangeResult { public long SettingsVersion { get; set; } public bool Changed { get; set; } public string? StoredValue { get; set; } }

/// <summary>
/// Settings are written ONLY through dbo.usp_AppSettings_Set (validation by data type + min/max, history row and version bump in
/// the same transaction). The portal adds an audit-chain entry in that transaction and invalidates the settings cache.
/// </summary>
public sealed class SettingsService(Db db, PortalAudit audit, ICurrentUser me, ISettingsProvider settings, SettingsRepository repo)
{
    public async Task<SettingChangeResult> SetAsync(string key, string scopeType, int? scopeId, string? value, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required for every settings change.");
        if (scopeType is not ("Global" or "Department" or "Employee")) throw new ReviewException("Invalid scope.");
        var def = await repo.GlobalAsync(key, ct) ?? throw new ReviewException("Unknown setting.");

        // Client-side style validation first (friendlier messages); the procedure validates again.
        if (value is not null) value = value.Trim();
        if (value is not null) ValidateTyped(def, value);

        try
        {
            var result = await db.InTransactionAsync(async (cn, tx) =>
            {
                var old = await cn.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT SettingValue FROM dbo.AppSettings WHERE SettingKey = @key AND ScopeType = @scopeType AND ((@scopeId IS NULL AND ScopeID IS NULL) OR ScopeID = @scopeId)",
                    new { key, scopeType, scopeId }, tx, cancellationToken: ct));
                var r = await cn.QuerySingleAsync<SettingChangeResult>(new CommandDefinition("dbo.usp_AppSettings_Set",
                    new { SettingKey = key, ScopeType = scopeType, ScopeID = scopeType == "Global" ? null : scopeId, SettingValue = value, ChangedBy = me.EmployeeId, Reason = reason },
                    tx, commandType: CommandType.StoredProcedure, cancellationToken: ct));
                if (r.Changed)
                    await audit.WriteAsync(cn, tx, value is null ? "SettingOverrideRemoved" : "SettingChanged", "AppSettings", $"{key}:{scopeType}:{scopeId}",
                        new { Key = key, ScopeType = scopeType, ScopeID = scopeId, Value = old },
                        new { Key = key, ScopeType = scopeType, ScopeID = scopeId, Value = r.StoredValue, r.SettingsVersion, Reason = reason }, ct);
                return r;
            }, ct);
            settings.Invalidate();
            return result;
        }
        catch (SqlException ex) when (ex.Number >= 50000)
        {
            throw new ReviewException(ex.Message.Replace("usp_AppSettings_Set: ", ""));
        }
    }

    private static void ValidateTyped(SettingRow def, string value)
    {
        switch (def.DataType)
        {
            case "int":
                if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i)) throw new ReviewException("Value must be a whole number.");
                Range(def, i);
                break;
            case "decimal":
                if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
                    throw new ReviewException("Value must be a number with '.' as decimal separator.");
                Range(def, d);
                break;
            case "bool":
                if (value is not ("true" or "false")) throw new ReviewException("Value must be true or false.");
                break;
            case "time":
                if (!TimeSpan.TryParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture, out _)) throw new ReviewException("Value must be a time HH:mm.");
                break;
            default:
                if (value.Length > 1000) throw new ReviewException("Value is too long.");
                break;
        }
    }

    private static void Range(SettingRow def, decimal v)
    {
        if (def.MinValue is not null && v < def.MinValue || def.MaxValue is not null && v > def.MaxValue)
            throw new ReviewException($"Value must be between {def.MinValue?.ToString("0.####", CultureInfo.InvariantCulture) ?? "-∞"} and {def.MaxValue?.ToString("0.####", CultureInfo.InvariantCulture) ?? "+∞"}.");
    }
}
