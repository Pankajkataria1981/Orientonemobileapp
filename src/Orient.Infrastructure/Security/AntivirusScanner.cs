using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Infrastructure.Services;

namespace Orient.Infrastructure.Security;

public enum AvScanResult : byte { NotScanned = 0, Clean = 1, Infected = 2, Error = 3 }

public interface IAntivirusScanner
{
    bool Enabled { get; }
    Task<AvScanResult> ScanAsync(byte[] content, CancellationToken ct);
}

/// <summary>
/// Optional hook for Windows Defender's command line scanner (ARCHITECTURE §11):
/// <c>MpCmdRun.exe -Scan -ScanType 3 -File &lt;temp file&gt; -DisableRemediation</c>. Exit code 0 = clean; 2 = threat found OR failure, see <see cref="Interpret"/>.
/// Api:AvScannerPath = "auto" (default, security review L-06) finds Defender's newest MpCmdRun.exe; an explicit path is used
/// as given (missing: scan error, upload refused while AvScanFailClosed); empty disables scanning (logged as a warning).
/// The temp file lives in a private folder and is always deleted.
/// </summary>
public sealed class DefenderAntivirusScanner : IAntivirusScanner
{
    private readonly ApiBehaviorOptions _o;
    private readonly ILogger<DefenderAntivirusScanner> logger;
    private readonly string? _path;

    public DefenderAntivirusScanner(IOptions<ApiBehaviorOptions> options, ILogger<DefenderAntivirusScanner> logger)
    {
        _o = options.Value;
        this.logger = logger;
        var configured = _o.AvScannerPath?.Trim();
        if (string.Equals(configured, "auto", StringComparison.OrdinalIgnoreCase))
        {
            _path = FindDefender();
            if (_path is null) logger.LogError("Api:AvScannerPath is 'auto' but Microsoft Defender's MpCmdRun.exe was not found: evidence uploads are NOT virus-scanned.");
            else logger.LogInformation("Evidence uploads are scanned with {Scanner}", _path);
        }
        else
        {
            _path = string.IsNullOrEmpty(configured) ? null : configured;
            if (_path is null) logger.LogWarning("Api:AvScannerPath is empty: evidence uploads are NOT virus-scanned.");
        }
    }

    public bool Enabled => _path is not null;
    public string? ScannerPath => _path;

    /// <summary>Newest Defender platform build (ProgramData/Microsoft/Windows Defender/Platform/&lt;version&gt;), then Program Files.</summary>
    public static string? FindDefender()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows Defender", "Platform");
            if (Directory.Exists(platform))
            {
                var newest = Directory.EnumerateDirectories(platform)
                    .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                    .Where(x => x.Version is not null && File.Exists(Path.Combine(x.Dir, "MpCmdRun.exe")))
                    .OrderByDescending(x => x.Version).Select(x => Path.Combine(x.Dir, "MpCmdRun.exe")).FirstOrDefault();
                if (newest is not null) return newest;
            }
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
            return File.Exists(pf) ? pf : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// MpCmdRun returns exit code 2 both for "threats found" AND for failures (e.g. "[Failed][0x80004005]" when Defender is
    /// turned off). Only an explicit "found N threats" report counts as infected; anything else that is not exit 0 is an error.
    /// </summary>
    public static AvScanResult Interpret(int exitCode, string output)
    {
        if (exitCode == 0) return AvScanResult.Clean;
        if (exitCode == 2 && !output.Contains("[Failed]", StringComparison.OrdinalIgnoreCase)
            && System.Text.RegularExpressions.Regex.IsMatch(output, @"found\s+[1-9][0-9]*\s+threat", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return AvScanResult.Infected;
        return AvScanResult.Error;
    }

    public async Task<AvScanResult> ScanAsync(byte[] content, CancellationToken ct)
    {
        if (_path is null) return AvScanResult.NotScanned;
        if (!File.Exists(_path)) { logger.LogError("AV scanner not found at {Path}", _path); return AvScanResult.Error; }
        var dir = Path.Combine(Path.GetTempPath(), "orient-avscan");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllBytesAsync(file, content, ct);
            var psi = new ProcessStartInfo(_path)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var a in new[] { "-Scan", "-ScanType", "3", "-File", file, "-DisableRemediation" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the AV scanner.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _o.AvScanTimeoutSeconds)));
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(true); } catch { /* already gone */ }
                logger.LogError("AV scan timed out");
                return AvScanResult.Error;
            }
            var output = await stdout;
            var result = Interpret(p.ExitCode, output);
            if (result == AvScanResult.Error) logger.LogError("AV scan failed (exit {Exit}): {Output}", p.ExitCode, output.Length > 500 ? output[..500] : output);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "AV scan failed");
            return AvScanResult.Error;
        }
        finally
        {
            try { File.Delete(file); } catch { /* best effort */ }
        }
    }
}
