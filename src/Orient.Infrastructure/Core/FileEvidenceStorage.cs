using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Domain;

namespace Orient.Infrastructure.Core;

/// <summary>
/// Stores evidence under {Root}\{yyyy}\{MM}\{kind}\{evidenceId}.{ext}. The file is first written to a temp
/// name and atomically moved, so a crash never leaves a half-written file under the final name.
/// </summary>
public sealed class FileEvidenceStorage : IEvidenceStorage
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".png", ".pdf", ".m4a", ".aac", ".apk", ".bin" };

    private readonly string _root;

    public FileEvidenceStorage(IOptions<EvidenceStorageOptions> options)
    {
        var root = options.Value.RootPath;
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("EvidenceStorage:RootPath is not configured.");
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    public Task<StoredEvidence> SaveAsync(Guid evidenceId, EvidenceKind kind, string extension, Stream content, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var folder = Path.Combine(now.ToString("yyyy"), now.ToString("MM"), kind.ToString());
        return SaveNamedAsync(folder, evidenceId.ToString("N") + NormalizeExtension(extension), content, ct);
    }

    public async Task<StoredEvidence> SaveNamedAsync(string folder, string fileName, Stream content, CancellationToken ct = default)
    {
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Invalid file name.", nameof(fileName));
        NormalizeExtension(Path.GetExtension(fileName));

        var relative = Path.Combine(folder, fileName);
        var full = ResolveSafe(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long size;
        string sha;
        await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[81920];
            int read;
            size = 0;
            while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                size += read;
            }
            await fs.FlushAsync(ct).ConfigureAwait(false);
            sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        File.Move(temp, full, overwrite: true);
        return new StoredEvidence(relative.Replace('\\', '/'), sha, size);
    }

    public Stream OpenRead(string relativePath) =>
        new FileStream(ResolveSafe(relativePath), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

    public bool Exists(string relativePath) => File.Exists(ResolveSafe(relativePath));

    public Task DeleteAsync(string relativePath, CancellationToken ct = default)
    {
        var full = ResolveSafe(relativePath);
        if (File.Exists(full)) File.Delete(full);
        return Task.CompletedTask;
    }

    public string GetFullPath(string relativePath) => ResolveSafe(relativePath);

    private string ResolveSafe(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Path escapes evidence root.");
        return full;
    }

    private static string NormalizeExtension(string extension)
    {
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        if (!AllowedExtensions.Contains(ext)) throw new ArgumentException($"Extension '{ext}' is not allowed.");
        return ext.ToLowerInvariant();
    }
}
