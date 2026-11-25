using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class FuelFilter : ListQuery
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public int? VehicleId { get; set; }
    public byte? Status { get; set; }
    public byte? MinRisk { get; set; }
    public byte? FuelType { get; set; }
    public string? Bill { get; set; }
}

public sealed class FuelListRow
{
    public Guid FuelTransactionID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string VehicleNumber { get; set; } = "";
    public bool Registered { get; set; }
    public byte FuelType { get; set; }
    public DateTime TransactionDateLocal { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public long OdometerKm { get; set; }
    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public decimal? AmountDifference { get; set; }
    public long? DistanceSinceLastKm { get; set; }
    public decimal? EfficiencyKmPerUnit { get; set; }
    public string? FuelStationName { get; set; }
    public string? BillNumber { get; set; }
    public bool AnyCorrected { get; set; }
    public byte VerificationStatus { get; set; }
    public byte RiskLevel { get; set; }
    public int RiskScore { get; set; }
    public int OpenAlerts { get; set; }
    public int Total { get; set; }
}

public sealed class FuelDetail
{
    public Guid FuelTransactionID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public int? VehicleID { get; set; }
    public string? RegistrationNumber { get; set; }
    public byte? VehicleFuelType { get; set; }
    public decimal? TankCapacity { get; set; }
    public decimal? ExpectedEfficiency { get; set; }
    public string? FuelStationName { get; set; }
    public decimal? StationLatitude { get; set; }
    public decimal? StationLongitude { get; set; }
    public byte FuelType { get; set; }
    public string? VehicleNumberDetected { get; set; } public decimal? VehicleNumberConfidence { get; set; } public string VehicleNumber { get; set; } = "";
    public bool VehicleNumberCorrected { get; set; } public string? VehicleNumberCorrectionReason { get; set; } public byte VehicleNumberSource { get; set; }
    public string? OdometerDetected { get; set; } public decimal? OdometerConfidence { get; set; } public long OdometerKm { get; set; }
    public bool OdometerCorrected { get; set; } public string? OdometerCorrectionReason { get; set; } public byte OdometerSource { get; set; }
    public string? RateDetected { get; set; } public decimal? RateConfidence { get; set; } public decimal Rate { get; set; }
    public bool RateCorrected { get; set; } public string? RateCorrectionReason { get; set; } public byte RateSource { get; set; }
    public string? QuantityDetected { get; set; } public decimal? QuantityConfidence { get; set; } public decimal Quantity { get; set; }
    public bool QuantityCorrected { get; set; } public string? QuantityCorrectionReason { get; set; } public byte QuantitySource { get; set; }
    public string? AmountDetected { get; set; } public decimal? AmountConfidence { get; set; } public decimal Amount { get; set; }
    public bool AmountCorrected { get; set; } public string? AmountCorrectionReason { get; set; } public byte AmountSource { get; set; }
    public string? BillNumberDetected { get; set; } public decimal? BillNumberConfidence { get; set; } public string? BillNumber { get; set; }
    public bool BillNumberCorrected { get; set; } public string? BillNumberCorrectionReason { get; set; } public byte? BillNumberSource { get; set; }
    public DateTime? BillDateLocal { get; set; }
    public bool ReceiptDeferred { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public DateTime ServerReceivedUtc { get; set; }
    public DateTime TransactionDateLocal { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public bool? IsMockLocation { get; set; }
    public bool MockLocationAppDetected { get; set; }
    public bool RootIndicators { get; set; }
    public bool IsEmulator { get; set; }
    public bool CapturedOffline { get; set; }
    public long? PreviousOdometerKm { get; set; }
    public long? DistanceSinceLastKm { get; set; }
    public decimal? EfficiencyKmPerUnit { get; set; }
    public decimal? ComputedAmount { get; set; }
    public decimal? AmountDifference { get; set; }
    public decimal? DistanceToStationMeters { get; set; }
    public byte VerificationStatus { get; set; }
    public int RiskScore { get; set; }
    public byte RiskLevel { get; set; }
    public string? Flags { get; set; }
}

public sealed class OcrRow
{
    public string FieldName { get; set; } = "";
    public byte Source { get; set; }
    public string? DetectedText { get; set; }
    public string? NormalizedValue { get; set; }
    public decimal? Confidence { get; set; }
    public bool? AgreesWithFinal { get; set; }
    public string? ModelName { get; set; }
    public int? DurationMs { get; set; }
    public DateTime ProcessedUtc { get; set; }
}

public sealed class FuelCorrectionRow
{
    public string FieldName { get; set; } = "";
    public string? DetectedValue { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string? Reason { get; set; }
    public string CorrectionStage { get; set; } = "";
    public string? CorrectedBy { get; set; }
    public DateTime CorrectedUtc { get; set; }
}

public sealed class FuelAlertRow
{
    public long FuelFraudAlertID { get; set; }
    public Guid FuelTransactionID { get; set; }
    public string RuleCode { get; set; } = "";
    public string Explanation { get; set; } = "";
    public int ScoreContribution { get; set; }
    public byte RiskLevel { get; set; }
    public byte Status { get; set; }
    public Guid? RelatedFuelTransactionID { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedUtc { get; set; }
    public string? ResolutionRemarks { get; set; }
    public string? EmployeeName { get; set; }
    public string? VehicleNumber { get; set; }
    public int EmployeeID { get; set; }
    public int Total { get; set; }
}

public sealed class FuelRepository(Db db)
{
    private static readonly Dictionary<string, string> Sorts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["time"] = "f.DeviceCaptureTimeUtc", ["employee"] = "e.FullName", ["vehicle"] = "f.VehicleNumberNormalized", ["amount"] = "f.Amount",
        ["risk"] = "f.RiskScore", ["status"] = "f.VerificationStatus"
    };

    public async Task<PagedList<FuelListRow>> ListAsync(FuelFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters(f));
        p.Add("BillNorm", string.IsNullOrWhiteSpace(f.Bill) ? null : new string(f.Bill.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray()));
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<FuelListRow>(new CommandDefinition($@"
SELECT f.FuelTransactionID, f.EmployeeID, e.EmployeeCode, e.FullName, f.VehicleNumber, CAST(CASE WHEN f.VehicleID IS NULL THEN 0 ELSE 1 END AS BIT) AS Registered,
       f.FuelType, f.TransactionDateLocal, f.DeviceCaptureTimeUtc, f.OdometerKm, f.Quantity, f.Rate, f.Amount, f.AmountDifference,
       f.DistanceSinceLastKm, f.EfficiencyKmPerUnit, f.FuelStationName, f.BillNumber,
       CAST(CASE WHEN f.VehicleNumberCorrected = 1 OR f.OdometerCorrected = 1 OR f.RateCorrected = 1 OR f.QuantityCorrected = 1 OR f.AmountCorrected = 1 OR f.BillNumberCorrected = 1 THEN 1 ELSE 0 END AS BIT) AS AnyCorrected,
       f.VerificationStatus, f.RiskLevel, f.RiskScore,
       (SELECT COUNT(*) FROM dbo.AppFuelFraudAlert AS fa WHERE fa.FuelTransactionID = f.FuelTransactionID AND fa.Status IN (1, 2)) AS OpenAlerts,
       COUNT(*) OVER () AS Total
FROM dbo.AppFuelTransaction AS f
JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE {scope.Sql("f.EmployeeID")}
  AND (@From IS NULL OR f.TransactionDateLocal >= @From) AND (@To IS NULL OR f.TransactionDateLocal <= @To)
  AND (@DepartmentId IS NULL OR e.DepartmentID = @DepartmentId) AND (@EmployeeId IS NULL OR f.EmployeeID = @EmployeeId)
  AND (@VehicleId IS NULL OR f.VehicleID = @VehicleId) AND (@Status IS NULL OR f.VerificationStatus = @Status)
  AND (@MinRisk IS NULL OR f.RiskLevel >= @MinRisk) AND (@FuelType IS NULL OR f.FuelType = @FuelType)
  AND (@BillNorm IS NULL OR f.BillNumberNormalized = @BillNorm)
ORDER BY {f.OrderBy(Sorts, "f.DeviceCaptureTimeUtc DESC")}
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<FuelListRow>.From(rows, f, r => r.Total);
    }

    public async Task<FuelDetail?> GetAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<FuelDetail>(new CommandDefinition(@"
SELECT f.*, e.EmployeeCode, e.FullName, d.DepartmentName, v.RegistrationNumber, v.FuelType AS VehicleFuelType, v.TankCapacity, v.ExpectedEfficiency,
       s.Latitude AS StationLatitude, s.Longitude AS StationLongitude
FROM dbo.AppFuelTransaction AS f
JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppVehicleMaster AS v ON v.VehicleID = f.VehicleID
LEFT JOIN dbo.AppFuelStationMaster AS s ON s.FuelStationID = f.FuelStationID
WHERE f.FuelTransactionID = @id", new { id }, cancellationToken: ct));
    }

    public async Task<(IReadOnlyList<OcrRow> Ocr, IReadOnlyList<FuelCorrectionRow> Corrections, IReadOnlyList<FuelAlertRow> Alerts)> ExtrasAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        using var m = await cn.QueryMultipleAsync(new CommandDefinition(@"
SELECT FieldName, Source, DetectedText, NormalizedValue, Confidence, AgreesWithFinal, ModelName, DurationMs, ProcessedUtc
FROM dbo.AppFuelOCRResult WHERE FuelTransactionID = @id ORDER BY FieldName, Source, ProcessedUtc;
SELECT c.FieldName, c.DetectedValue, c.OldValue, c.NewValue, c.Reason, c.CorrectionStage, e.FullName AS CorrectedBy, c.CorrectedUtc
FROM dbo.AppFuelCorrectionAudit AS c LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = c.CorrectedByEmployeeID
WHERE c.FuelTransactionID = @id ORDER BY c.CorrectedUtc;
SELECT a.FuelFraudAlertID, a.FuelTransactionID, a.RuleCode, a.Explanation, a.ScoreContribution, a.RiskLevel, a.Status, a.RelatedFuelTransactionID,
       a.CreatedUtc, r.FullName AS ResolvedBy, a.ResolvedUtc, a.ResolutionRemarks
FROM dbo.AppFuelFraudAlert AS a LEFT JOIN dbo.AppEmployee AS r ON r.EmployeeID = a.ResolvedByEmployeeID
WHERE a.FuelTransactionID = @id ORDER BY a.ScoreContribution DESC;", new { id }, cancellationToken: ct));
        return ((await m.ReadAsync<OcrRow>()).ToList(), (await m.ReadAsync<FuelCorrectionRow>()).ToList(), (await m.ReadAsync<FuelAlertRow>()).ToList());
    }
}
