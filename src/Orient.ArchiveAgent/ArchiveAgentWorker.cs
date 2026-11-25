using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Contracts;

namespace Orient.ArchiveAgent;

/// <summary>
/// Pulls evidence from the OrientOne server into a local append-only archive, RE-VERIFIES each file's SHA-256, and
/// confirms it to the server so the server may later delete its own copy. Also pushes offloaded files back when an
/// admin requests a restore. This agent NEVER deletes anything from the local archive.
/// </summary>
public sealed class ArchiveAgentWorker(IHttpClientFactory httpFactory, IOptions<AgentOptions> options, ILogger<ArchiveAgentWorker> logger)
    : BackgroundService
{
    public const string HttpClientName = "orient-archive";
    private readonly AgentOptions _o = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(_o.ArchiveRoot);
        logger.LogInformation("Orient archive agent started. Server {Server}, archive {Root}, every {Interval}s.",
            _o.ServerBaseUrl, _o.ArchiveRoot, _o.PollIntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var archived = await PullAndConfirmAsync(stoppingToken);
                var restored = await PushRestoresAsync(stoppingToken);
                if (archived > 0 || restored > 0)
                    logger.LogInformation("Cycle complete: {Archived} archived+confirmed, {Restored} restored.", archived, restored);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Archive cycle failed; will retry next interval.");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(30, _o.PollIntervalSeconds)), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        logger.LogInformation("Orient archive agent stopping.");
    }

    private HttpClient Client() => httpFactory.CreateClient(HttpClientName);

    private async Task<int> PullAndConfirmAsync(CancellationToken ct)
    {
        var http = Client();
        long after = 0;
        var batch = new List<ArchiveConfirmItem>();
        var total = 0;

        while (!ct.IsCancellationRequested)
        {
            var page = await http.GetFromJsonAsync<ArchivePendingResponse>(
                $"{ApiRoutes.Archive.Pending}?afterRowNo={after}&take={_o.PageSize}", ct) ?? new ArchivePendingResponse();
            if (page.Items.Count == 0) break;

            foreach (var item in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                var localPath = LocalPath(item.StoragePath);
                try
                {
                    if (File.Exists(localPath) && await FileSha256Async(localPath, ct) == item.Sha256.ToLowerInvariant())
                    {
                        // Already archived and verified (e.g. a prior crash before confirm) — just confirm.
                        batch.Add(new ArchiveConfirmItem { EvidenceId = item.EvidenceId, Sha256 = item.Sha256 });
                    }
                    else if (await DownloadAndStoreAsync(http, item, localPath, ct))
                    {
                        batch.Add(new ArchiveConfirmItem { EvidenceId = item.EvidenceId, Sha256 = item.Sha256 });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Failed to archive evidence {EvidenceId} ({Path})", item.EvidenceId, item.StoragePath);
                }

                if (batch.Count >= _o.ConfirmBatchSize) { total += await ConfirmAsync(http, batch, ct); batch.Clear(); }
            }

            if (page.NextAfterRowNo is not { } next) break;
            after = next;
        }

        if (batch.Count > 0) total += await ConfirmAsync(http, batch, ct);
        return total;
    }

    /// <summary>Downloads one file, verifies its SHA-256 against the manifest, and writes it atomically. False if it must be skipped.</summary>
    private async Task<bool> DownloadAndStoreAsync(HttpClient http, ArchivePendingItem item, string localPath, CancellationToken ct)
    {
        using var resp = await http.GetAsync(ApiRoutes.Archive.File.Replace("{evidenceId}", item.EvidenceId.ToString()), HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogWarning("Evidence {EvidenceId} not available on the server (not found); skipping.", item.EvidenceId);
            return false;
        }
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);

        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(sha, item.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Checksum mismatch downloading {EvidenceId}: expected {Expected}, got {Actual}. NOT confirming.",
                item.EvidenceId, item.Sha256, sha);
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        var temp = localPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, ct);
        File.Move(temp, localPath, overwrite: true);
        return true;
    }

    private async Task<int> ConfirmAsync(HttpClient http, List<ArchiveConfirmItem> items, CancellationToken ct)
    {
        var req = new ArchiveConfirmRequest { Items = items.ToList(), AgentId = _o.AgentId };
        using var resp = await http.PostAsJsonAsync(ApiRoutes.Archive.Confirm, req, ct);
        resp.EnsureSuccessStatusCode();
        var result = await resp.Content.ReadFromJsonAsync<ArchiveConfirmResponse>(ct) ?? new ArchiveConfirmResponse();
        if (result.Rejected > 0)
            logger.LogWarning("Server accepted {Accepted}, rejected {Rejected} confirmations.", result.Accepted, result.Rejected);
        return result.Accepted;
    }

    private async Task<int> PushRestoresAsync(CancellationToken ct)
    {
        var http = Client();
        var list = await http.GetFromJsonAsync<ArchiveRestoreResponse>($"{ApiRoutes.Archive.RestoreRequests}?take=200", ct) ?? new ArchiveRestoreResponse();
        var done = 0;
        foreach (var item in list.Items)
        {
            ct.ThrowIfCancellationRequested();
            var localPath = LocalPath(item.StoragePath);
            if (!File.Exists(localPath))
            {
                logger.LogError("Restore requested for {EvidenceId} but it is MISSING from the archive ({Path}).", item.EvidenceId, item.StoragePath);
                continue;
            }
            try
            {
                var bytes = await File.ReadAllBytesAsync(localPath, ct);
                using var content = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(bytes);
                fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(string.IsNullOrEmpty(item.ContentType) ? "application/octet-stream" : item.ContentType);
                content.Add(fileContent, "file", Path.GetFileName(localPath));
                using var resp = await http.PutAsync(ApiRoutes.Archive.Restore.Replace("{evidenceId}", item.EvidenceId.ToString()), content, ct);
                resp.EnsureSuccessStatusCode();
                var r = await resp.Content.ReadFromJsonAsync<ArchiveRestoreResult>(ct) ?? new ArchiveRestoreResult();
                if (r.Restored) { done++; logger.LogInformation("Restored {EvidenceId} to the server.", item.EvidenceId); }
                else logger.LogWarning("Server rejected restore of {EvidenceId}: {Reason}", item.EvidenceId, r.Reason);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to restore {EvidenceId}", item.EvidenceId);
            }
        }
        return done;
    }

    private string LocalPath(string storagePath)
    {
        var rel = storagePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(_o.ArchiveRoot, rel));
        var root = Path.GetFullPath(_o.ArchiveRoot) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Storage path '{storagePath}' escapes the archive root.");
        return full;
    }

    private static async Task<string> FileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
