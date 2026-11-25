namespace Orient.Mobile.Core;

/// <summary>
/// Last trusted time reference: the server's clock at <see cref="ServerUtc"/> corresponded to the device's elapsed-since-boot
/// counter <see cref="ElapsedMs"/> during boot <see cref="BootId"/>. <see cref="HighWaterUtc"/> is the latest trusted time ever seen.
/// </summary>
public readonly record struct ClockAnchor(DateTime ServerUtc, long ElapsedMs, long BootId, DateTime HighWaterUtc)
{
    public bool IsSet => ServerUtc > DateTime.MinValue;
}

/// <summary>
/// Security review L-09: the offline-unlock window must not be extendable by setting the phone clock back.
/// Within one boot, "now" is derived from the server time at the last online contact plus the monotonic elapsed-since-boot
/// counter (Android SystemClock.elapsedRealtime, which keeps counting in deep sleep and cannot be changed by the user);
/// the wall clock is ignored. After a reboot the counter restarts, so the wall clock is accepted only if it has not gone
/// back before the highest trusted time already seen; then a new anchor is taken.
/// Pure logic (no MAUI) so it is unit-testable.
/// </summary>
public static class TrustedClock
{
    /// <summary>Tolerance for normal clock corrections (NTP / network time) after a reboot.</summary>
    public static readonly TimeSpan BackwardTolerance = TimeSpan.FromMinutes(5);

    /// <returns>
    /// Now = trusted current UTC time, or null when the clock was moved back (offline unlock must be refused until the next
    /// online sign-in). Next = the anchor to persist.
    /// </returns>
    public static (DateTime? Now, ClockAnchor Next) Evaluate(ClockAnchor anchor, DateTime deviceUtc, long elapsedMs, long bootId)
    {
        if (!anchor.IsSet)
        {
            // Session from before this protection: start anchoring from the device clock, but never below the grant time.
            var start = Max(deviceUtc, anchor.HighWaterUtc);
            if (deviceUtc < anchor.HighWaterUtc - BackwardTolerance) return (null, anchor);
            return (start, new ClockAnchor(start, elapsedMs, bootId, start));
        }

        if (bootId == anchor.BootId && elapsedMs >= anchor.ElapsedMs)
        {
            var now = anchor.ServerUtc + TimeSpan.FromMilliseconds(elapsedMs - anchor.ElapsedMs);
            return (now, anchor with { HighWaterUtc = Max(anchor.HighWaterUtc, now) });
        }

        // Rebooted: the elapsed counter restarted. Only the wall clock is available; it must not be behind what we already trusted.
        if (deviceUtc < anchor.HighWaterUtc - BackwardTolerance) return (null, anchor);
        var resumed = Max(deviceUtc, anchor.HighWaterUtc);
        return (resumed, new ClockAnchor(resumed, elapsedMs, bootId, resumed));
    }

    /// <summary>A fresh anchor from a server response (login, heartbeat, sync).</summary>
    public static ClockAnchor FromServer(DateTime serverUtc, long elapsedMs, long bootId, ClockAnchor previous) =>
        new(serverUtc, elapsedMs, bootId, serverUtc); // the server is authoritative, also when it is behind the old high-water mark

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
