using Orient.Contracts;
using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>
/// Holds the salary-slip verification grant IN MEMORY ONLY (never persisted, never logged). It expires at the server's
/// ExpiresUtc (or after <see cref="FallbackLifetime"/> when the server sent none) and is cleared on logout.
/// </summary>
public sealed class SalaryGrantHolder
{
    public static readonly TimeSpan FallbackLifetime = TimeSpan.FromMinutes(10);
    private readonly object _lock = new();
    private string? _grant;
    private DateTime _expiresUtc;

    public void Set(string grant, DateTime? serverExpiresUtc, DateTime utcNow)
    {
        lock (_lock)
        {
            _grant = grant;
            _expiresUtc = serverExpiresUtc is DateTime e
                ? (e.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(e, DateTimeKind.Utc) : e.ToUniversalTime())
                : utcNow + FallbackLifetime;
        }
    }

    /// <summary>The grant, or null when absent/expired (an expired grant is wiped).</summary>
    public string? Get(DateTime utcNow)
    {
        lock (_lock)
        {
            if (_grant == null) return null;
            if (utcNow >= _expiresUtc) { _grant = null; return null; }
            return _grant;
        }
    }

    public DateTime? ExpiresUtc(DateTime utcNow) => Get(utcNow) == null ? null : _expiresUtc;

    public void Clear()
    {
        lock (_lock) { _grant = null; _expiresUtc = DateTime.MinValue; }
    }
}

/// <summary>One month in the salary slip list.</summary>
public sealed record SalaryMonthRow(int Year, int Month, SalarySlipDto? Slip)
{
    public bool Available => Slip is { FileStatus: SalarySlipFileStatus.Available };
}

public static class SalarySlipMonths
{
    /// <summary>
    /// The last <paramref name="historyMonths"/> months (newest first, starting with the current month) with the slip
    /// when the server listed one. Slips outside the window that the server still returned are appended (newest first).
    /// </summary>
    public static IReadOnlyList<SalaryMonthRow> Build(int historyMonths, DateTime todayLocal, IEnumerable<SalarySlipDto> slips)
    {
        historyMonths = Math.Clamp(historyMonths, 1, 36);
        var byMonth = new Dictionary<(int, int), SalarySlipDto>();
        foreach (var s in slips)
            if (!byMonth.TryGetValue((s.SalaryYear, s.SalaryMonth), out var existing) || s.UploadedUtc > existing.UploadedUtc)
                byMonth[(s.SalaryYear, s.SalaryMonth)] = s;

        var rows = new List<SalaryMonthRow>();
        var cursor = new DateTime(todayLocal.Year, todayLocal.Month, 1);
        for (var i = 0; i < historyMonths; i++)
        {
            var key = (cursor.Year, cursor.Month);
            rows.Add(new SalaryMonthRow(cursor.Year, cursor.Month, byMonth.GetValueOrDefault(key)));
            byMonth.Remove(key);
            cursor = cursor.AddMonths(-1);
        }
        rows.AddRange(byMonth.Values.OrderByDescending(s => s.SalaryYear).ThenByDescending(s => s.SalaryMonth)
            .Select(s => new SalaryMonthRow(s.SalaryYear, s.SalaryMonth, s)));
        return rows;
    }

    /// <summary>File name for a downloaded slip (no employee data in the name).</summary>
    public static string FileName(int year, int month) => $"SalarySlip_{year:0000}-{month:00}.pdf";

    /// <summary>True when the bytes start with the PDF magic "%PDF".</summary>
    public static bool LooksLikePdf(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F';
}
