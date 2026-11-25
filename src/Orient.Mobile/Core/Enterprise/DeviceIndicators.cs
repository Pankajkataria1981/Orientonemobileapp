using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>Raw facts read from the phone. Every one is a heuristic; none is proof of tampering.</summary>
public sealed record DeviceProbe(
    IReadOnlyList<string> SuPathsFound,
    string? BuildTags,
    bool? RoDebuggable,
    string? BuildType,
    bool DeveloperOptionsOn,
    bool AdbEnabled,
    bool DebuggerAttached);

public sealed record DeviceIndicator(string EventType, AlertSeverity Severity, string Details);

/// <summary>
/// Turns a <see cref="DeviceProbe"/> into DeviceSecurityEventDto indicators (design §3, "indicators only").
/// Details always say "indicator" — the app never claims the phone is rooted or tampered.
/// </summary>
public static class DeviceIndicators
{
    public static IReadOnlyList<DeviceIndicator> Evaluate(DeviceProbe p)
    {
        var list = new List<DeviceIndicator>();
        var root = new List<string>();
        if (p.SuPathsFound.Count > 0) root.Add("su/magisk paths present: " + string.Join(",", p.SuPathsFound.Take(5)));
        if ((p.BuildTags ?? "").Contains("test-keys", StringComparison.OrdinalIgnoreCase)) root.Add("build tags contain test-keys");
        if (p.RoDebuggable == true) root.Add("ro.debuggable=1");
        if (p.BuildType is "eng" or "userdebug") root.Add("build type " + p.BuildType);
        if (root.Count > 0)
            list.Add(new(DeviceSecurityEventTypes.RootIndicator, AlertSeverity.Warning, Limit("Indicator only (not proof): " + string.Join("; ", root))));
        if (p.DeveloperOptionsOn)
            list.Add(new(DeviceSecurityEventTypes.DeveloperOptionsOn, AlertSeverity.Info,
                "Indicator only: developer options are enabled" + (p.AdbEnabled ? " (USB debugging on)" : "")));
        if (p.DebuggerAttached)
            list.Add(new(DeviceSecurityEventTypes.DebuggerAttached, AlertSeverity.Warning, "Indicator only: a debugger is attached to the app"));
        return list;
    }

    /// <summary>Stable fingerprint of the indicator set, so the same state is reported only once.</summary>
    public static string Fingerprint(IEnumerable<DeviceIndicator> indicators) =>
        string.Join("|", indicators.Select(i => i.EventType + ":" + i.Details).OrderBy(s => s, StringComparer.Ordinal));

    private static string Limit(string s) => s.Length <= 1000 ? s : s[..1000];
}
