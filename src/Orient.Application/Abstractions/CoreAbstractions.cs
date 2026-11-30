using System.Data;
using Orient.Domain;

namespace Orient.Application.Abstractions;

/// <summary>Creates open SQL Server connections. Implementations must apply the configured connection string.</summary>
public interface IDbConnectionFactory
{
    Task<IDbConnection> OpenAsync(CancellationToken ct = default);
}

public interface IClock
{
    DateTime UtcNow { get; }
    /// <summary>Converts a UTC instant to the organisation's local business date (TimeZoneId setting, default IST).</summary>
    DateTime ToLocal(DateTime utc);
}

public interface IPasswordHasher
{
    string Hash(string password);
    /// <summary>Constant-time verification. <paramref name="needsRehash"/> is true when parameters are outdated.</summary>
    bool Verify(string password, string encodedHash, out bool needsRehash);
}

public sealed record AuditEntry(
    string Action,
    string EntityType,
    string? EntityId,
    int? ActorEmployeeId,
    string ActorType = "Employee",       // Employee | Admin | System | Device
    string? OldValues = null,
    string? NewValues = null,
    string? IpAddress = null,
    string? CorrelationId = null);

/// <summary>Writes tamper-evident audit records (AppAuditLog hash chain via usp_AppAuditLog_Insert).</summary>
public interface IAuditWriter
{
    Task WriteAsync(AuditEntry entry, CancellationToken ct = default);
}

/// <summary>Effective settings resolution: Global, overridden by Department, overridden by Employee.</summary>
public interface ISettingsProvider
{
    Task<long> GetVersionAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetEffectiveAsync(int? employeeId, CancellationToken ct = default);
    Task<string?> GetAsync(string key, int? employeeId = null, CancellationToken ct = default);
    Task<int> GetIntAsync(string key, int fallback, int? employeeId = null, CancellationToken ct = default);
    Task<decimal> GetDecimalAsync(string key, decimal fallback, int? employeeId = null, CancellationToken ct = default);
    Task<bool> GetBoolAsync(string key, bool fallback, int? employeeId = null, CancellationToken ct = default);
    void Invalidate();
}

/// <summary>One resolved fuel-capture step for a caller: already enabled, in final order, with its mandatory flag.</summary>
public sealed record EffectiveFuelStep(string Code, string Name, string? NameHindi, string EvidenceKind, bool Required, int Order);

/// <summary>
/// Resolves the effective fuel-capture workflow for a caller: Global, overridden by Role (strictest across the
/// caller's roles), overridden by User. Returns only enabled steps, in order. Backed by AppFuelCaptureStep(Config).
/// </summary>
public interface IFuelWorkflowProvider
{
    Task<long> GetVersionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<EffectiveFuelStep>> GetEffectiveAsync(int? employeeId, CancellationToken ct = default);
    void Invalidate();
}

public sealed record StoredEvidence(string RelativePath, string Sha256, long SizeBytes);

/// <summary>
/// Evidence binary store (NTFS folder outside any web root). Paths are relative to the configured root and
/// built only from GUIDs and dates — never from client-supplied file names.
/// </summary>
public interface IEvidenceStorage
{
    Task<StoredEvidence> SaveAsync(Guid evidenceId, EvidenceKind kind, string extension, Stream content, CancellationToken ct = default);
    Task<StoredEvidence> SaveNamedAsync(string folder, string fileName, Stream content, CancellationToken ct = default);
    Stream OpenRead(string relativePath);
    bool Exists(string relativePath);
    Task DeleteAsync(string relativePath, CancellationToken ct = default);
    string GetFullPath(string relativePath);
}
