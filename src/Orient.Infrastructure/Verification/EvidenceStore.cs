using System.Data;
using Dapper;
using Orient.Application.Evidence;
using Orient.Application.Rules;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Verification;

public sealed class EvidenceRow
{
    public Guid EvidenceID { get; set; }
    public byte OwnerType { get; set; }
    public Guid OwnerID { get; set; }
    public int EmployeeID { get; set; }
    public byte Kind { get; set; }
    public string DeclaredSha256 { get; set; } = "";
    public long DeclaredSizeBytes { get; set; }
    public string ContentType { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public DateTime DeclaredUtc { get; set; }
    public decimal? SharpnessScore { get; set; }
    public decimal? BrightnessScore { get; set; }
    public byte? FacesDetected { get; set; }
    public bool? LivenessPassed { get; set; }
    public bool? ManualCapture { get; set; }
    public DateTime? ReceivedUtc { get; set; }
    public string? StoredSha256 { get; set; }
    public string? StoragePath { get; set; }
    public long? PerceptualHash { get; set; }
    public byte? ServerFacesDetected { get; set; }

    public EvidenceKind EvidenceKind => (EvidenceKind)Kind;

    /// <summary>As an EvidenceRef for the rule engines; the server face count (when measured) overrides the device's.</summary>
    public EvidenceRef ToRef() => new()
    {
        EvidenceId = EvidenceID, Kind = EvidenceKind, Sha256 = DeclaredSha256.Trim(), SizeBytes = DeclaredSizeBytes, ContentType = ContentType,
        CapturedUtc = Db.Utc(CapturedUtc), SharpnessScore = (double?)SharpnessScore, BrightnessScore = (double?)BrightnessScore,
        FacesDetected = ServerFacesDetected ?? FacesDetected, LivenessPassed = LivenessPassed, ManualCapture = ManualCapture
    };
}

/// <summary>Extra rule codes produced by the API/worker on top of Orient.Application RuleCodes.</summary>
public static class ExtraRuleCodes
{
    public const string SelfieManualCapture = "SELFIE_MANUAL_CAPTURE";
    public const string ServerOcrUnavailable = "SERVER_OCR_UNAVAILABLE";
    public const string ReceiptLate = "RECEIPT_LATE";
    public const string PhotoOfScreen = "PHOTO_OF_SCREEN";
    public const string VehicleAutoCorrected = "VEHICLE_AUTO_CORRECTED";
}

/// <summary>Evidence persistence + duplicate queries shared by API (declaration at receipt) and worker (verification).</summary>
public static class EvidenceStore
{
    public const string Columns = """
        EvidenceID, OwnerType, OwnerID, EmployeeID, Kind, DeclaredSha256, DeclaredSizeBytes, ContentType, CapturedUtc, DeclaredUtc, SharpnessScore,
        BrightnessScore, FacesDetected, LivenessPassed, ManualCapture, ReceivedUtc, StoredSha256, StoragePath, PerceptualHash, ServerFacesDetected
        """;

    public static async Task<List<EvidenceRow>> ForOwnerAsync(IDbConnection cn, IDbTransaction? tx, OwnerType ownerType, Guid ownerId, CancellationToken ct) =>
        (await cn.QueryAsync<EvidenceRow>(new CommandDefinition(
            $"SELECT {Columns} FROM dbo.AppEvidence WHERE OwnerType = @ownerType AND OwnerID = @ownerId ORDER BY RowNo",
            new { ownerType = (byte)ownerType, ownerId }, tx, cancellationToken: ct))).ToList();

    public static async Task<IReadOnlyList<Guid>> MissingAsync(IDbConnection cn, IDbTransaction? tx, OwnerType ownerType, Guid ownerId, CancellationToken ct) =>
        (await cn.QueryAsync<Guid>(new CommandDefinition(
            "SELECT EvidenceID FROM dbo.AppEvidence WHERE OwnerType = @ownerType AND OwnerID = @ownerId AND ReceivedUtc IS NULL ORDER BY RowNo",
            new { ownerType = (byte)ownerType, ownerId }, tx, cancellationToken: ct))).ToList();

    /// <summary>
    /// Declares evidence for an owner (ReceivedUtc NULL until the binary arrives). Ids already declared for the SAME owner and employee are
    /// skipped (idempotent); ids that belong to another owner/employee raise a 409.
    /// </summary>
    public static async Task DeclareAsync(IDbConnection cn, IDbTransaction tx, OwnerType ownerType, Guid ownerId, int employeeId,
        IReadOnlyList<EvidenceRef> evidence, CancellationToken ct)
    {
        foreach (var e in evidence)
        {
            var existing = await cn.QuerySingleOrDefaultAsync<EvidenceRow>(new CommandDefinition(
                $"SELECT {Columns} FROM dbo.AppEvidence WITH (UPDLOCK, HOLDLOCK) WHERE EvidenceID = @id", new { id = e.EvidenceId }, tx, cancellationToken: ct));
            if (existing is not null)
            {
                if (existing.OwnerID != ownerId || existing.OwnerType != (byte)ownerType || existing.EmployeeID != employeeId)
                    throw Application.Common.OrientApiException.Conflict($"Evidence id {e.EvidenceId} is already used by another record.");
                continue;
            }
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppEvidence (EvidenceID, OwnerType, OwnerID, EmployeeID, Kind, DeclaredSha256, DeclaredSizeBytes, ContentType, CapturedUtc,
                                        SharpnessScore, BrightnessScore, FacesDetected, LivenessPassed, ManualCapture)
                VALUES (@EvidenceId, @OwnerType, @OwnerId, @EmployeeId, @Kind, @Sha, @Size, @ContentType, @CapturedUtc,
                        @Sharpness, @Brightness, @Faces, @Liveness, @Manual)
                """, new
            {
                e.EvidenceId, OwnerType = (byte)ownerType, OwnerId = ownerId, EmployeeId = employeeId, Kind = (byte)e.Kind,
                Sha = Db.Ansi(EvidencePolicy.NormalizeSha256(e.Sha256), 64, true), Size = e.SizeBytes, ContentType = Db.Ansi(Db.Truncate(e.ContentType, 100), 100),
                CapturedUtc = e.CapturedUtc, Sharpness = Db.Score(e.SharpnessScore), Brightness = Db.Score(e.BrightnessScore),
                Faces = e.FacesDetected is { } f ? (byte?)Math.Clamp(f, 0, 255) : null, Liveness = e.LivenessPassed, Manual = e.ManualCapture
            }, tx, cancellationToken: ct));
        }
    }

    /// <summary>Other evidence rows (different owner) whose declared or stored SHA-256 equals one of the given hashes.</summary>
    public static async Task<Dictionary<string, int>> ExactDuplicatesAsync(IDbConnection cn, IDbTransaction? tx, Guid ownerId, IEnumerable<string> hashes, CancellationToken ct)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var h in hashes.Select(EvidencePolicy.NormalizeSha256).Distinct())
        {
            if (!EvidencePolicy.IsSha256Hex(h)) continue;
            var n = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(DISTINCT x.OwnerID) FROM (
                    SELECT OwnerID FROM dbo.AppEvidence WHERE DeclaredSha256 = @h AND OwnerID <> @ownerId
                    UNION ALL
                    SELECT OwnerID FROM dbo.AppEvidence WHERE StoredSha256 = @h AND OwnerID <> @ownerId) AS x
                """, new { h = Db.Ansi(h, 64, true), ownerId }, tx, cancellationToken: ct));
            result[h] = n;
        }
        return result;
    }
}

/// <summary>Per evidence id: (byte-identical matches, perceptual near-duplicates) in OTHER owners.</summary>
public sealed class ImageDuplicates
{
    public static readonly ImageDuplicates None = new();
    public Dictionary<Guid, (int Exact, int Near)> ByEvidence { get; } = new();

    public (int Exact, int Near) For(Guid? evidenceId) =>
        evidenceId is { } id && ByEvidence.TryGetValue(id, out var v) ? v : (0, 0);

    public (int Exact, int Near) Sum(IEnumerable<EvidenceRef> refs, Func<EvidenceRef, bool> filter)
    {
        int exact = 0, near = 0;
        foreach (var r in refs.Where(filter)) { var v = For(r.EvidenceId); exact += v.Exact; near += v.Near; }
        return (exact, near);
    }

    public static async Task<ImageDuplicates> ExactOnlyAsync(IDbConnection cn, IDbTransaction? tx, Guid ownerId, IReadOnlyList<EvidenceRef> evidence, CancellationToken ct)
    {
        var d = new ImageDuplicates();
        var exact = await EvidenceStore.ExactDuplicatesAsync(cn, tx, ownerId, evidence.Select(e => e.Sha256), ct);
        foreach (var e in evidence)
            d.ByEvidence[e.EvidenceId] = (exact.TryGetValue(EvidencePolicy.NormalizeSha256(e.Sha256), out var n) ? n : 0, 0);
        return d;
    }
}

/// <summary>Persists rule results (append-only evaluation passes) and summarises them on the owner row.</summary>
public static class VerificationWriter
{
    private static readonly HashSet<string> AiCodes = new(StringComparer.Ordinal)
        { RuleCodes.OcrDisagreement, ExtraRuleCodes.PhotoOfScreen, ExtraRuleCodes.ServerOcrUnavailable };

    public static string Flags(IEnumerable<RuleResult> results)
    {
        var s = string.Join(",", results.Where(r => !r.Passed).Select(r => r.RuleCode).Distinct());
        return s.Length <= 1000 ? s : s[..1000];
    }

    public static IReadOnlyList<string> FlagList(string? flags) =>
        string.IsNullOrWhiteSpace(flags) ? Array.Empty<string>() : flags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Inserts one evaluation pass. All rows share @EvaluatedUtc so readers can pick the latest pass.</summary>
    public static Task InsertAsync(IDbConnection cn, IDbTransaction? tx, OwnerType ownerType, Guid ownerId, IEnumerable<RuleResult> results,
        DateTime evaluatedUtc, CancellationToken ct, IReadOnlySet<string>? aiCodes = null) =>
        cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppVerificationResult (OwnerType, OwnerID, RuleCode, Passed, ScoreContribution, Details, Source, RuleVersion, EvaluatedUtc)
            VALUES (@OwnerType, @OwnerId, @RuleCode, @Passed, @Score, @Details, @Source, 1, @EvaluatedUtc)
            """, results.Select(r => new
        {
            OwnerType = (byte)ownerType, OwnerId = ownerId, RuleCode = Db.Ansi(Db.Truncate(r.RuleCode, 50), 50), r.Passed, r.Score,
            Details = Db.Truncate(r.Explanation, 1000),
            Source = Db.Ansi((aiCodes ?? AiCodes).Contains(r.RuleCode) ? "AI" : "Server", 10), EvaluatedUtc = evaluatedUtc
        }).ToArray(), tx, cancellationToken: ct));

    /// <summary>Selfie captured with the manual shutter (no automatic face detection) — low-score review flag.</summary>
    public static IEnumerable<RuleResult> ManualCaptureFlags(IEnumerable<EvidenceRef> evidence) =>
        evidence.Where(e => e.ManualCapture == true && EvidencePolicy.IsSelfie(e.Kind))
                .Select(e => RuleResult.Flag(ExtraRuleCodes.SelfieManualCapture, 5, $"{e.Kind} was captured manually (automatic face capture was not used)."));
}
