using System.Text.RegularExpressions;
using Orient.Domain;

namespace Orient.Application.Evidence;

/// <summary>Physical file families the server accepts (detected from magic bytes, never from extension/Content-Type).</summary>
public enum EvidenceFileFamily { Image, Pdf, Audio }

/// <summary>Which evidence kinds an owner transaction may declare and which file types each kind may carry.</summary>
public static partial class EvidencePolicy
{
    public const int MaxEvidencePerTransaction = 20;

    private static readonly Dictionary<OwnerType, EvidenceKind[]> KindsByOwner = new()
    {
        [OwnerType.Attendance] = new[] { EvidenceKind.AttendanceSelfie },
        [OwnerType.DutySession] = new[] { EvidenceKind.DutyStartSelfie },
        [OwnerType.Visit] = new[] { EvidenceKind.VisitCheckInSelfie, EvidenceKind.VisitCheckOutPhoto, EvidenceKind.VisitSupportingPhoto, EvidenceKind.VisitDocument, EvidenceKind.VisitVoiceNote },
        [OwnerType.Fuel] = new[] { EvidenceKind.FuelNumberPlate, EvidenceKind.FuelOdometer, EvidenceKind.FuelPumpDisplay, EvidenceKind.FuelPumpBefore, EvidenceKind.FuelReceiptPhoto, EvidenceKind.FuelReceiptPdf, EvidenceKind.FuelSelfie }
    };

    public static bool IsAllowedFor(OwnerType owner, EvidenceKind kind) =>
        KindsByOwner.TryGetValue(owner, out var kinds) && kinds.Contains(kind);

    public static IReadOnlyCollection<EvidenceFileFamily> AllowedFamilies(EvidenceKind kind) => kind switch
    {
        EvidenceKind.FuelReceiptPdf => new[] { EvidenceFileFamily.Pdf },
        EvidenceKind.VisitDocument => new[] { EvidenceFileFamily.Image, EvidenceFileFamily.Pdf },
        EvidenceKind.VisitVoiceNote => new[] { EvidenceFileFamily.Audio },
        _ => new[] { EvidenceFileFamily.Image }
    };

    public static bool IsSelfie(EvidenceKind kind) =>
        kind is EvidenceKind.AttendanceSelfie or EvidenceKind.DutyStartSelfie or EvidenceKind.VisitCheckInSelfie or EvidenceKind.FuelSelfie;

    /// <summary>Images that are compared for re-use across different owners (selfies use a stricter near-duplicate threshold).</summary>
    public static bool IsImageKind(EvidenceKind kind) => AllowedFamilies(kind).Contains(EvidenceFileFamily.Image);

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();

    /// <summary>Lower-case hex SHA-256 (64 chars). Upper-case input is accepted and normalised by the caller.</summary>
    public static bool IsSha256Hex(string? value) => value is not null && Sha256Regex().IsMatch(value);

    public static string NormalizeSha256(string? value) => (value ?? "").Trim().ToLowerInvariant();
}
