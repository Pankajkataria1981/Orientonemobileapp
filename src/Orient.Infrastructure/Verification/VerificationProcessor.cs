using System.Data;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Application.Evidence;
using Orient.Application.Rules;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Ai;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Imaging;
using Orient.Infrastructure.Services;

namespace Orient.Infrastructure.Verification;

public sealed class VerificationOptions
{
    public const string Section = "Workers:Verification";
    public int IntervalSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 10;
    /// <summary>Processing lease: a claimed record is invisible to other worker instances for this long.</summary>
    public int LeaseMinutes { get; set; } = 15;
    /// <summary>When Ollama is unavailable the record is retried after this delay…</summary>
    public int OcrRetryMinutes { get; set; } = 10;
    /// <summary>…until it has waited this long; then it is finalised without server OCR (recorded as SERVER_OCR_UNAVAILABLE).</summary>
    public int OcrMaxWaitHours { get; set; } = 6;
    public int NearDuplicateWindowDays { get; set; } = 90;
    public int SelfieNearDuplicateMaxDistance { get; set; } = 4;
    public int DocumentNearDuplicateMaxDistance { get; set; } = 6;
    /// <summary>Risk level at or above which an AppAlert is raised and supervisors are notified (non-fuel; fuel uses FuelAlertThreshold).</summary>
    public RiskLevel AlertRiskLevel { get; set; } = RiskLevel.High;
    /// <summary>When true, the (advisory) server OCR pass is skipped for a fuel image whose device OCR was already strong
    /// (device-sourced and confidence ≥ <see cref="ServerOcrSkipDeviceConfidence"/>). It still runs for weak, missing or
    /// manually entered values, and always for the receipt (bill cross-check), so the model is used only where it adds
    /// value — cutting OCR load and the dependence on the OCR server.</summary>
    public bool ServerOcrConfidenceGating { get; set; }
    public double ServerOcrSkipDeviceConfidence { get; set; } = 0.90;
}

/// <summary>
/// Finalises records in UnderVerification: server OCR (Ollama), selfie face/screen check, image re-use (SHA-256 + dHash), full rule
/// re-evaluation, AppVerificationResult pass, fuel fraud alerts, AppAlert + supervisor notifications. Final status is Verified or Flagged.
/// Claims work with UPDATE TOP(n) … WITH (READPAST) using UpdatedUtc as a lease, so several worker instances never process the same row.
/// </summary>
public sealed class VerificationProcessor(
    IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, RuleContextLoader rules, IEvidenceStorage storage,
    IVisionOcrClient ocr, IOptions<VerificationOptions> options, IOptions<OllamaOptions> ollama, ILogger<VerificationProcessor> logger,
    Audit.IAuditEventWriter audit)
{
    private readonly VerificationOptions _o = options.Value;
    private readonly bool _aiEnabled = ollama.Value.Enabled;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var claimed = await ClaimAsync(ct);
        foreach (var (type, id) in claimed)
        {
            try { await ProcessAsync(type, id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
            {
                logger.LogError(ex, "Verification of {OwnerType} {Id} failed; it will be retried after the lease expires", type, id);
            }
        }
        return claimed.Count;
    }

    public async Task<List<(OwnerType Type, Guid Id)>> ClaimAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var lease = now.AddMinutes(_o.LeaseMinutes);
        var result = new List<(OwnerType, Guid)>();
        using var cn = await factory.OpenAsync(ct);
        foreach (var t in new[] { OwnerType.Fuel, OwnerType.Attendance, OwnerType.Visit, OwnerType.DutySession })
        {
            var take = _o.BatchSize - result.Count;
            if (take <= 0) break;
            var (table, idCol, _, _) = OwnerTables.For(t);
            var ids = await cn.QueryAsync<Guid>(new CommandDefinition($"""
                UPDATE TOP (@take) o SET UpdatedUtc = @lease
                OUTPUT inserted.{idCol}
                FROM {table} AS o WITH (READPAST, ROWLOCK)
                WHERE o.VerificationStatus = 1 AND (o.UpdatedUtc IS NULL OR o.UpdatedUtc <= @now)
                """, new { take, lease, now }, cancellationToken: ct));
            result.AddRange(ids.Select(i => (t, i)));
        }
        return result;
    }

    private sealed class OcrState { public bool Unavailable; public bool AnyAttempted; public List<RuleResult> Extra { get; } = new(); }

    public async Task ProcessAsync(OwnerType type, Guid id, CancellationToken ct)
    {
        var now = clock.UtcNow;
        List<EvidenceRow> evidence;
        OwnerInfo owner;
        using (var cn = await factory.OpenAsync(ct))
        {
            owner = await OwnerTables.GetAsync(cn, null, type, id, ct) ?? throw new InvalidOperationException("Owner vanished.");
            if (owner.Status != VerificationStatus.UnderVerification) return;
            evidence = await EvidenceStore.ForOwnerAsync(cn, null, type, id, ct);
        }

        var state = new OcrState();
        RuleContextLoader.ServerOcrValues? serverOcr = null;
        if (!_aiEnabled)
        {
            // Server AI switched off by configuration (Ollama:Enabled=false): finalise immediately, recording that no AI check ran.
            if (type == OwnerType.Fuel || evidence.Any(e => EvidencePolicy.IsSelfie(e.EvidenceKind)))
                state.Extra.Add(RuleResult.Pass(ExtraRuleCodes.ServerOcrUnavailable, "Server AI/OCR is disabled by configuration; no independent server check was made."));
        }
        else
        {
            await SelfieChecksAsync(owner.EmployeeId, evidence, state, ct);
            if (type == OwnerType.Fuel && await settings.GetBoolAsync(SettingKeys.EnableServerOCR, true, owner.EmployeeId, ct))
                serverOcr = await FuelOcrAsync(id, evidence, state, ct);
        }

        if (state.Unavailable)
        {
            var waited = now - owner.ServerReceivedUtc;
            if (waited < TimeSpan.FromHours(_o.OcrMaxWaitHours))
            {
                using var cn = await factory.OpenAsync(ct);
                var (table, idCol, _, _) = OwnerTables.For(type);
                await cn.ExecuteAsync(new CommandDefinition($"UPDATE {table} SET UpdatedUtc = @retry WHERE {idCol} = @id AND VerificationStatus = 1",
                    new { retry = now.AddMinutes(_o.OcrRetryMinutes), id }, cancellationToken: ct));
                logger.LogInformation("Server OCR unavailable; {OwnerType} {Id} postponed", type, id);
                return;
            }
            state.Extra.Add(RuleResult.Pass(ExtraRuleCodes.ServerOcrUnavailable,
                $"Server AI/OCR was unavailable for {waited.TotalHours:0} h; finalised without independent server checks."));
        }

        var dups = await DuplicatesAsync(id, evidence, ct);
        // re-read: selfie checks may have updated ServerFacesDetected
        await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var current = await OwnerTables.GetAsync(cn, tx, type, id, ct, lockRow: true);
            if (current is null || current.Status != VerificationStatus.UnderVerification) return 0;
            evidence = await EvidenceStore.ForOwnerAsync(cn, tx, type, id, ct);
            var results = type switch
            {
                OwnerType.Attendance => await AttendanceResultsAsync(cn, tx, id, dups, ct),
                OwnerType.DutySession => await DutyResultsAsync(cn, tx, id, evidence, dups, ct),
                OwnerType.Visit => (await rules.VisitAsync(cn, tx, id, now, dups, evidence, ct))?.Results.ToList() ?? new List<RuleResult>(),
                _ => null
            };
            int score;
            RiskLevel level;
            if (type == OwnerType.Fuel)
            {
                // Fleet-aware auto-correction: when the server read a plate that exactly matches an active company vehicle
                // and the submitted (often weak on-device) value differs, snap the final number to the real fleet plate
                // BEFORE evaluation, so the vehicle profile / history rules all run against the correct vehicle.
                await FuelVehicleAutoCorrectAsync(cn, tx, id, current.EmployeeId, serverOcr?.VehicleNumber, state.Extra, ct);
                var eval = await FuelEvaluation.RunAsync(cn, tx, rules, settings, id, now, dups, serverOcr, state.Extra, ct);
                results = eval.Results.ToList();
                (score, level) = (eval.Score, eval.Level);
                await FuelAlertsAsync(cn, tx, id, eval, ct);
            }
            else
            {
                results!.AddRange(state.Extra);
                score = RiskScoring.Total(results);
                level = RiskScoring.ToLevel(score);
                await VerificationWriter.InsertAsync(cn, tx, type, id, results, now, ct);
                var (table0, idCol0, _, _) = OwnerTables.For(type);
                await cn.ExecuteAsync(new CommandDefinition($"UPDATE {table0} SET RiskScore = @score, RiskLevel = @level, Flags = @flags WHERE {idCol0} = @id",
                    new { score, level = (byte)level, flags = VerificationWriter.Flags(results), id }, tx, cancellationToken: ct));
            }
            var status = RiskScoring.ToStatus(results);
            var (table, idCol, _, _) = OwnerTables.For(type);
            await cn.ExecuteAsync(new CommandDefinition($"UPDATE {table} SET VerificationStatus = @status, UpdatedUtc = @now WHERE {idCol} = @id AND VerificationStatus = 1",
                new { status = (byte)status, now, id }, tx, cancellationToken: ct));
            if (type == OwnerType.Fuel && status == VerificationStatus.Verified) await FuelVehicleOdometer.AcceptAsync(cn, tx, id, ct);
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppActivityTimeline SET VerificationStatus = @status, UpdatedUtc = @now WHERE ReferenceType = @ot AND ReferenceID = @id",
                new { status = (byte)status, now, ot = (byte)type, id }, tx, cancellationToken: ct));
            await AlertsAsync(cn, tx, type, id, current.EmployeeId, results, score, level, ct);
            // Central audit (design §2): verified / flagged (+ failed rule codes; fuel fraud alerts are one row per failed fuel rule).
            var failed = results.Where(x => !x.Passed).Select(x => x.RuleCode).Distinct().ToList();
            await audit.WriteAsync(new Audit.AuditEventEntry
            {
                Module = Audit.AuditModules.Verification, Action = status == VerificationStatus.Verified ? "Verified" : "Flagged", EntityType = type.ToString(),
                EntityId = id.ToString(), EmployeeId = current.EmployeeId, Category = AuditEventCategory.Business,
                Severity = status == VerificationStatus.Verified ? AuditEventSeverity.Info : AuditEventSeverity.Warning,
                NewValue = new { status = status.ToString(), score, level = level.ToString(), failedRules = failed, fuelFraudAlerts = type == OwnerType.Fuel ? failed.Count : 0 }
            }, cn, tx, ct);
            logger.LogInformation("{OwnerType} {Id} finalised: {Status}, risk {Score} ({Level})", type, id, status, score, level);
            return 0;
        }, ct);
    }

    // ------------------------------------------------------------------ AI checks
    private async Task<byte[]?> LoadImageAsync(EvidenceRow e, CancellationToken ct)
    {
        if (e.StoragePath is null || !storage.Exists(e.StoragePath)) return null;
        await using var s = storage.OpenRead(e.StoragePath);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        var inspection = ImageAnalyzer.Inspect(ms.ToArray(), maxDimension: 1600);
        return inspection.IsValid ? inspection.Sanitized : null;
    }

    private async Task SelfieChecksAsync(int employeeId, List<EvidenceRow> evidence, OcrState state, CancellationToken ct)
    {
        if (!await settings.GetBoolAsync(SettingKeys.EnableFaceVerification, true, employeeId, ct)) return;
        foreach (var e in evidence.Where(x => EvidencePolicy.IsSelfie(x.EvidenceKind) && x.ReceivedUtc is not null && x.ServerFacesDetected is null))
        {
            var jpeg = await LoadImageAsync(e, ct);
            if (jpeg is null) continue;
            state.AnyAttempted = true;
            var r = await ocr.ReadAsync(OcrDocumentKind.SelfieCheck, jpeg, ct);
            if (!r.Success) { state.Unavailable |= IsUnavailable(r); continue; }
            if (r.FaceCount is { } faces)
            {
                using var cn = await factory.OpenAsync(ct);
                await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppEvidence SET ServerFacesDetected = @faces WHERE EvidenceID = @id",
                    new { faces = (byte)Math.Clamp(faces, 0, 255), id = e.EvidenceID }, cancellationToken: ct));
            }
            if (r.LooksLikePhotoOfScreen == true)
                state.Extra.Add(RuleResult.Flag(ExtraRuleCodes.PhotoOfScreen, 30, $"Server AI ({r.Model}) suggests the {e.EvidenceKind} may be a photo of a screen or printout."));
        }
    }

    /// <summary>"Model returned no JSON" is a read failure, not an outage; HTTP/timeouts/disabled are outages (retry later).</summary>
    private static bool IsUnavailable(VisionOcrResult r) => r.Error is not null && !r.Error.StartsWith("Model returned no JSON", StringComparison.Ordinal);

    private sealed record DeviceFieldConfidence(
        decimal? VehicleNumberConfidence, byte VehicleNumberSource,
        decimal? OdometerConfidence, byte OdometerSource,
        decimal? RateConfidence, byte RateSource,
        decimal? QuantityConfidence, byte QuantitySource,
        decimal? AmountConfidence, byte AmountSource);

    /// <summary>Device OCR is "strong" for a field when it came from the device camera OCR (Source = Device, not manual)
    /// with confidence at or above the threshold. The server pass is skipped only when every field an image would produce
    /// is strong; the receipt is always read. Advisory, so skipping never changes an outcome by itself.</summary>
    private static bool ShouldRunServerOcr(OcrDocumentKind kind, DeviceFieldConfidence dc, double threshold)
    {
        bool Strong(decimal? conf, byte source) => source == 1 /* OcrSource.Device */ && conf is { } c && (double)c >= threshold;
        return kind switch
        {
            OcrDocumentKind.NumberPlate => !Strong(dc.VehicleNumberConfidence, dc.VehicleNumberSource),
            OcrDocumentKind.Odometer    => !Strong(dc.OdometerConfidence, dc.OdometerSource),
            OcrDocumentKind.PumpDisplay => !(Strong(dc.RateConfidence, dc.RateSource)
                                             && Strong(dc.QuantityConfidence, dc.QuantitySource)
                                             && Strong(dc.AmountConfidence, dc.AmountSource)),
            _ => true, // receipt (bill cross-check) and anything else: always read
        };
    }

    private async Task<RuleContextLoader.ServerOcrValues> FuelOcrAsync(Guid id, List<EvidenceRow> evidence, OcrState state, CancellationToken ct)
    {
        using (var cn = await factory.OpenAsync(ct))
        {
            var done = (await cn.QueryAsync<Guid>(new CommandDefinition(
                "SELECT DISTINCT EvidenceID FROM dbo.AppFuelOCRResult WHERE FuelTransactionID = @id AND Source = 2 AND EvidenceID IS NOT NULL", new { id }, cancellationToken: ct))).ToHashSet();
            // Confidence gate: when enabled, only run the (advisory) server OCR where the device read was weak / missing /
            // manual; images whose device fields are all strong are skipped so the model is used only where it helps.
            var deviceConf = _o.ServerOcrConfidenceGating
                ? await cn.QuerySingleOrDefaultAsync<DeviceFieldConfidence>(new CommandDefinition(
                    "SELECT VehicleNumberConfidence, VehicleNumberSource, OdometerConfidence, OdometerSource, RateConfidence, RateSource, QuantityConfidence, QuantitySource, AmountConfidence, AmountSource FROM dbo.AppFuelTransaction WHERE FuelTransactionID = @id",
                    new { id }, cancellationToken: ct))
                : null;
            foreach (var e in evidence.Where(x => x.ReceivedUtc is not null && !done.Contains(x.EvidenceID)))
            {
                OcrDocumentKind? kind = e.EvidenceKind switch
                {
                    EvidenceKind.FuelNumberPlate => OcrDocumentKind.NumberPlate,
                    EvidenceKind.FuelOdometer => OcrDocumentKind.Odometer,
                    EvidenceKind.FuelPumpDisplay => OcrDocumentKind.PumpDisplay,
                    EvidenceKind.FuelReceiptPhoto => OcrDocumentKind.Receipt,
                    _ => null
                };
                if (kind is null) continue;
                if (deviceConf is not null && !ShouldRunServerOcr(kind.Value, deviceConf, _o.ServerOcrSkipDeviceConfidence)) continue;
                var jpeg = await LoadImageAsync(e, ct);
                if (jpeg is null) continue;
                state.AnyAttempted = true;
                var sw = Stopwatch.StartNew();
                var r = await ocr.ReadAsync(kind.Value, jpeg, ct);
                if (!r.Success) { state.Unavailable |= IsUnavailable(r); continue; }
                var fields = new List<(string Field, string? Value)>();
                switch (kind)
                {
                    case OcrDocumentKind.NumberPlate: fields.Add(("VehicleNumber", r.VehicleNumber)); break;
                    case OcrDocumentKind.Odometer: fields.Add(("Odometer", N(r.Odometer))); break;
                    case OcrDocumentKind.PumpDisplay:
                        fields.Add(("Rate", N(r.Rate))); fields.Add(("Quantity", N(r.Quantity))); fields.Add(("Amount", N(r.Amount)));
                        if (r.LooksLikePhotoOfScreen == true)
                            state.Extra.Add(RuleResult.Flag(ExtraRuleCodes.PhotoOfScreen, 30, "Server AI suggests the pump display photo is a photo of a screen or printout."));
                        break;
                    case OcrDocumentKind.Receipt:
                        fields.Add(("BillNumber", r.BillNumber)); fields.Add(("BillDate", r.BillDate)); fields.Add(("StationName", r.StationName));
                        fields.Add(("VehicleNumber", r.VehicleNumber)); fields.Add(("Rate", N(r.Rate))); fields.Add(("Quantity", N(r.Quantity))); fields.Add(("Amount", N(r.Amount)));
                        break;
                }
                // A row with NULL text records "read, nothing legible", so the image is not OCR'd again.
                if (fields.All(f => f.Value is null)) fields = new List<(string, string?)> { (fields[0].Field, null) };
                foreach (var (field, value) in fields)
                    await cn.ExecuteAsync(new CommandDefinition("""
                        INSERT dbo.AppFuelOCRResult (FuelTransactionID, EvidenceID, FieldName, Source, DetectedText, NormalizedValue, Confidence, ModelName, DurationMs)
                        VALUES (@id, @evidenceId, @field, 2, @value, @value, @conf, @model, @ms)
                        """, new
                    {
                        id, evidenceId = e.EvidenceID, field = Db.Ansi(field, 30), value = Db.Truncate(value, 100), conf = Db.Score(r.Confidence),
                        model = Db.Ansi(Db.Truncate(r.Model, 100), 100), ms = (int)sw.ElapsedMilliseconds
                    }, cancellationToken: ct));
            }

            var rows = (await cn.QueryAsync<(string FieldName, string? NormalizedValue, byte Kind)>(new CommandDefinition("""
                SELECT o.FieldName, o.NormalizedValue, e.Kind FROM dbo.AppFuelOCRResult AS o JOIN dbo.AppEvidence AS e ON e.EvidenceID = o.EvidenceID
                WHERE o.FuelTransactionID = @id AND o.Source = 2 AND o.NormalizedValue IS NOT NULL
                """, new { id }, cancellationToken: ct))).ToList();
            string? Pick(string field, params EvidenceKind[] preference) =>
                preference.Select(k => rows.FirstOrDefault(r => r.FieldName == field && r.Kind == (byte)k).NormalizedValue).FirstOrDefault(v => v is not null);
            decimal? Dec(string? v) => FuelFraudRules.TryParseDecimal(v, out var d) ? d : null;
            var result = new RuleContextLoader.ServerOcrValues(
                Pick("VehicleNumber", EvidenceKind.FuelNumberPlate, EvidenceKind.FuelReceiptPhoto),
                Dec(Pick("Odometer", EvidenceKind.FuelOdometer)),
                Dec(Pick("Rate", EvidenceKind.FuelPumpDisplay, EvidenceKind.FuelReceiptPhoto)),
                Dec(Pick("Quantity", EvidenceKind.FuelPumpDisplay, EvidenceKind.FuelReceiptPhoto)),
                Dec(Pick("Amount", EvidenceKind.FuelPumpDisplay, EvidenceKind.FuelReceiptPhoto)));

            // Agreement of server OCR with the submitted final values (for the reviewer screen).
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE o SET AgreesWithFinal = CASE o.FieldName
                    WHEN 'VehicleNumber' THEN CASE WHEN o.NormalizedValue = f.VehicleNumberNormalized THEN 1 ELSE 0 END
                    WHEN 'Odometer' THEN CASE WHEN TRY_CONVERT(DECIMAL(18,3), o.NormalizedValue) BETWEEN f.OdometerKm - 1 AND f.OdometerKm + 1 THEN 1 ELSE 0 END
                    WHEN 'Rate' THEN CASE WHEN ABS(TRY_CONVERT(DECIMAL(18,3), o.NormalizedValue) - f.Rate) <= 0.05 THEN 1 ELSE 0 END
                    WHEN 'Quantity' THEN CASE WHEN ABS(TRY_CONVERT(DECIMAL(18,3), o.NormalizedValue) - f.Quantity) <= 0.02 THEN 1 ELSE 0 END
                    WHEN 'Amount' THEN CASE WHEN ABS(TRY_CONVERT(DECIMAL(18,3), o.NormalizedValue) - f.Amount) <= 1 THEN 1 ELSE 0 END
                    WHEN 'BillNumber' THEN CASE WHEN o.NormalizedValue = f.BillNumber THEN 1 ELSE 0 END END
                FROM dbo.AppFuelOCRResult AS o JOIN dbo.AppFuelTransaction AS f ON f.FuelTransactionID = o.FuelTransactionID
                WHERE o.FuelTransactionID = @id AND o.Source = 2 AND o.NormalizedValue IS NOT NULL
                """, new { id }, cancellationToken: ct));
            return result;
        }
    }

    /// <summary>
    /// When the server vision model read a number plate that exactly matches an ACTIVE company vehicle, and that differs
    /// from the submitted final value, replace the final VehicleNumber / VehicleID with the real fleet registration and
    /// mark it corrected. Exact normalized match only (RegistrationNormalized is unique) — never a fuzzy guess, so a bad
    /// read can never silently rewrite the record; anything else stays flagged for the reviewer via AgreesWithFinal.
    /// </summary>
    private async Task FuelVehicleAutoCorrectAsync(IDbConnection cn, IDbTransaction tx, Guid id, int employeeId,
        string? serverPlate, List<RuleResult> extra, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverPlate)) return;
        var plate = Orient.Domain.VehicleNumber.Normalize(serverPlate);
        if (!Orient.Domain.VehicleNumber.LooksValid(plate)) return;

        var cur = await cn.QuerySingleOrDefaultAsync<(string? Norm, int? VehicleId)>(new CommandDefinition(
            "SELECT VehicleNumberNormalized AS Norm, VehicleID AS VehicleId FROM dbo.AppFuelTransaction WHERE FuelTransactionID = @id",
            new { id }, tx, cancellationToken: ct));
        if (string.Equals(cur.Norm, plate, StringComparison.Ordinal)) return; // already the right plate

        var match = await cn.QuerySingleOrDefaultAsync<(int VehicleID, string RegistrationNumber)>(new CommandDefinition(
            "SELECT VehicleID, RegistrationNumber FROM dbo.AppVehicleMaster WHERE RegistrationNormalized = @plate AND IsActive = 1",
            new { plate = Db.Ansi(plate, 20) }, tx, cancellationToken: ct));
        if (match.VehicleID == 0) return; // not a real active fleet plate — leave it for the reviewer

        await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.AppFuelTransaction
               SET VehicleNumber = @display, VehicleNumberNormalized = @plate, VehicleID = @vehicleId,
                   VehicleNumberCorrected = 1, VehicleNumberCorrectionReason = @reason
             WHERE FuelTransactionID = @id
            """, new { display = match.RegistrationNumber, plate, vehicleId = match.VehicleID,
                       reason = "Auto-corrected from plate photo (server OCR matched an active fleet vehicle)", id }, tx, cancellationToken: ct));

        extra.Add(RuleResult.Pass(ExtraRuleCodes.VehicleAutoCorrected,
            $"Vehicle number auto-corrected from '{cur.Norm}' to '{plate}': the plate photo read by server AI matches an active fleet vehicle."));

        await audit.WriteAsync(new Audit.AuditEventEntry
        {
            Module = Audit.AuditModules.Verification, Action = "VehicleAutoCorrected", EntityType = OwnerType.Fuel.ToString(),
            EntityId = id.ToString(), EmployeeId = employeeId, Category = AuditEventCategory.Business, Severity = AuditEventSeverity.Info,
            OldValue = new { vehicleNumber = cur.Norm, vehicleId = cur.VehicleId },
            NewValue = new { vehicleNumber = plate, vehicleId = match.VehicleID, reason = "server OCR matched active fleet vehicle" }
        }, cn, tx, ct);

        logger.LogInformation("Fuel {Id}: vehicle auto-corrected {Old} -> {New} (server OCR fleet match)", id, cur.Norm, plate);
    }

    private static string? N(decimal? d) => d?.ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ Image re-use
    private sealed class HashRow
    {
        public Guid EvidenceID { get; set; }
        public Guid OwnerID { get; set; }
        public long PerceptualHash { get; set; }
    }

    public async Task<ImageDuplicates> DuplicatesAsync(Guid ownerId, IReadOnlyList<EvidenceRow> evidence, CancellationToken ct)
    {
        var d = new ImageDuplicates();
        using var cn = await factory.OpenAsync(ct);
        var exact = await EvidenceStore.ExactDuplicatesAsync(cn, null, ownerId, evidence.Select(e => e.DeclaredSha256), ct);
        var since = clock.UtcNow.AddDays(-_o.NearDuplicateWindowDays);
        foreach (var e in evidence)
        {
            var ex = exact.TryGetValue(EvidencePolicy.NormalizeSha256(e.DeclaredSha256), out var n) ? n : 0;
            var near = 0;
            if (e.PerceptualHash is { } ph)
            {
                var selfie = EvidencePolicy.IsSelfie(e.EvidenceKind);
                var kinds = selfie
                    ? new[] { EvidenceKind.AttendanceSelfie, EvidenceKind.DutyStartSelfie, EvidenceKind.VisitCheckInSelfie, EvidenceKind.FuelSelfie }.Select(k => (int)k).ToArray()
                    : new[] { (int)e.Kind };
                var max = selfie ? _o.SelfieNearDuplicateMaxDistance : _o.DocumentNearDuplicateMaxDistance;
                var candidates = await cn.QueryAsync<HashRow>(new CommandDefinition("""
                    SELECT EvidenceID, OwnerID, PerceptualHash FROM dbo.AppEvidence
                    WHERE PerceptualHash IS NOT NULL AND OwnerID <> @ownerId AND Kind IN @kinds AND ReceivedUtc >= @since
                      AND (StoredSha256 IS NULL OR StoredSha256 <> @sha)
                    """, new { ownerId, kinds, since, sha = Db.Ansi(e.StoredSha256 ?? e.DeclaredSha256, 64, true) }, commandTimeout: 120, cancellationToken: ct));
                near = candidates.Where(c => ImageAnalyzer.HammingDistance(c.PerceptualHash, ph) <= max).Select(c => c.OwnerID).Distinct().Count();
            }
            d.ByEvidence[e.EvidenceID] = (ex, near);
        }
        return d;
    }

    // ------------------------------------------------------------------ Rule contexts rebuilt from SQL
    private sealed class AttendanceRow
    {
        public int EmployeeID { get; set; }
        public byte AttendanceType { get; set; }
        public byte Category { get; set; }
        public int? ReportingLocationID { get; set; }
        public DateTime DeviceCaptureTimeUtc { get; set; }
        public DateTime ServerReceivedUtc { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public decimal? AccuracyMeters { get; set; }
        public decimal? AltitudeMeters { get; set; }
        public DateTime? FixTimeUtc { get; set; }
        public string? LocationProvider { get; set; }
        public bool? IsMockLocation { get; set; }
        public bool MockLocationAppDetected { get; set; }
        public bool DeveloperOptionsEnabled { get; set; }
        public bool RootIndicators { get; set; }
        public bool IsEmulator { get; set; }
        public bool AutoTimeEnabled { get; set; }
        public bool CapturedOffline { get; set; }
    }

    private async Task<List<RuleResult>> AttendanceResultsAsync(IDbConnection cn, IDbTransaction tx, Guid id, ImageDuplicates dups, CancellationToken ct)
    {
        var a = await cn.QuerySingleAsync<AttendanceRow>(new CommandDefinition("SELECT * FROM dbo.AppAttendance WHERE AttendanceID = @id", new { id }, tx, cancellationToken: ct));
        var evidence = await EvidenceStore.ForOwnerAsync(cn, tx, OwnerType.Attendance, id, ct);
        var req = new AttendanceSubmitRequest
        {
            AttendanceId = id, AttendanceType = (AttendanceType)a.AttendanceType, Category = (AttendanceCategory)a.Category, ReportingLocationId = a.ReportingLocationID,
            DeviceCaptureTimeUtc = Db.Utc(a.DeviceCaptureTimeUtc), CapturedOffline = a.CapturedOffline,
            Location = Fix(a.Latitude, a.Longitude, a.AccuracyMeters, a.AltitudeMeters, a.FixTimeUtc ?? a.DeviceCaptureTimeUtc, a.LocationProvider, a.IsMockLocation),
            Signals = Signals(a.MockLocationAppDetected, a.DeveloperOptionsEnabled, a.RootIndicators, a.IsEmulator, a.AutoTimeEnabled),
            Evidence = evidence.Select(e => e.ToRef()).ToList()
        };
        var ctx = await rules.AttendanceAsync(cn, tx, a.EmployeeID, req, Db.Utc(a.ServerReceivedUtc), dups, ct);
        var (results, distance, inside) = AttendanceRules.Evaluate(ctx);
        await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppAttendance SET DistanceFromLocationMeters = @d, InsideGeofence = @inside WHERE AttendanceID = @id",
            new { d = distance is null ? (decimal?)null : Math.Round((decimal)Math.Min(distance.Value, 99_999_999), 2), inside, id }, tx, cancellationToken: ct));
        return results.Concat(VerificationWriter.ManualCaptureFlags(req.Evidence)).ToList();
    }

    private sealed class DutyRow
    {
        public int EmployeeID { get; set; }
        public DateTime DeviceStartTimeUtc { get; set; }
        public DateTime ServerStartReceivedUtc { get; set; }
        public decimal? StartLatitude { get; set; }
        public decimal? StartLongitude { get; set; }
        public decimal? StartAccuracyMeters { get; set; }
        public decimal? StartAltitudeMeters { get; set; }
        public DateTime? StartFixTimeUtc { get; set; }
        public string? StartLocationProvider { get; set; }
        public bool? StartIsMockLocation { get; set; }
        public bool StartCapturedOffline { get; set; }
        public bool MockLocationAppDetected { get; set; }
        public bool DeveloperOptionsEnabled { get; set; }
        public bool RootIndicators { get; set; }
        public bool IsEmulator { get; set; }
        public bool AutoTimeEnabled { get; set; }
    }

    private async Task<List<RuleResult>> DutyResultsAsync(IDbConnection cn, IDbTransaction tx, Guid id, List<EvidenceRow> evidence, ImageDuplicates dups, CancellationToken ct)
    {
        var d = await cn.QuerySingleAsync<DutyRow>(new CommandDefinition("SELECT * FROM dbo.AppDutySession WHERE DutySessionID = @id", new { id }, tx, cancellationToken: ct));
        var fix = Fix(d.StartLatitude, d.StartLongitude, d.StartAccuracyMeters, d.StartAltitudeMeters, d.StartFixTimeUtc ?? d.DeviceStartTimeUtc, d.StartLocationProvider, d.StartIsMockLocation);
        return (await rules.DutyAsync(d.EmployeeID, fix, Signals(d.MockLocationAppDetected, d.DeveloperOptionsEnabled, d.RootIndicators, d.IsEmulator, d.AutoTimeEnabled),
            Db.Utc(d.DeviceStartTimeUtc), d.StartCapturedOffline, Db.Utc(d.ServerStartReceivedUtc), evidence.Select(e => e.ToRef()).ToList(), dups, ct)).ToList();
    }

    private static GeoFix? Fix(decimal? lat, decimal? lon, decimal? acc, decimal? alt, DateTime fixTime, string? provider, bool? mock) =>
        lat is null || lon is null ? null : new GeoFix
        {
            Latitude = (double)lat, Longitude = (double)lon, AccuracyMeters = (double?)acc, AltitudeMeters = (double?)alt, FixTimeUtc = Db.Utc(fixTime),
            Provider = provider, IsMock = mock == true
        };

    private static DeviceSignals Signals(bool mock, bool dev, bool root, bool emu, bool autoTime) => new()
    {
        MockLocationAppDetected = mock, DeveloperOptionsEnabled = dev, RootIndicators = root, IsEmulator = emu, AutoTimeEnabled = autoTime
    };

    // ------------------------------------------------------------------ Alerts
    private async Task FuelAlertsAsync(IDbConnection cn, IDbTransaction tx, Guid id, FuelEvaluationResult eval, CancellationToken ct)
    {
        var fuelCodes = typeof(RuleCodes).GetFields().Select(f => (string)f.GetValue(null)!).ToHashSet();
        foreach (var r in eval.Results.Where(r => !r.Passed && fuelCodes.Contains(r.RuleCode)).GroupBy(r => r.RuleCode).Select(g => g.OrderByDescending(x => x.Score).First()))
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                IF EXISTS (SELECT 1 FROM dbo.AppFuelFraudAlert WHERE FuelTransactionID = @id AND RuleCode = @code)
                    UPDATE dbo.AppFuelFraudAlert SET Explanation = @explanation, ScoreContribution = @score, RiskLevel = @level, RelatedFuelTransactionID = @related
                    WHERE FuelTransactionID = @id AND RuleCode = @code AND Status IN (1, 2);
                ELSE
                    INSERT dbo.AppFuelFraudAlert (FuelTransactionID, RuleCode, Explanation, ScoreContribution, RiskLevel, RelatedFuelTransactionID)
                    VALUES (@id, @code, @explanation, @score, @level, @related);
                """, new
            {
                id, code = Db.Ansi(r.RuleCode, 50), explanation = Db.Truncate(r.Explanation, 1000), score = r.Score, level = (byte)eval.Level,
                related = r.RuleCode == RuleCodes.DuplicateReceipt ? eval.Computed.DuplicateBillTransactionId
                        : r.RuleCode == RuleCodes.OdometerRollback ? eval.Computed.PreviousTransactionId : null
            }, tx, cancellationToken: ct));
        }
    }

    private async Task AlertsAsync(IDbConnection cn, IDbTransaction tx, OwnerType type, Guid id, int employeeId, IReadOnlyList<RuleResult> results, int score, RiskLevel level,
        CancellationToken ct)
    {
        var failed = results.Where(r => !r.Passed).Select(r => r.RuleCode).ToHashSet();
        var dept = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT DepartmentID FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }, tx, cancellationToken: ct));
        async Task Raise(AlertType t, AlertSeverity sev, string title, string? message) =>
            await OpsWriter.RaiseAlertAsync(cn, tx, t, sev, $"{t}:{type}:{id:N}", title, message, employeeId, null, dept, type, id, ct: ct);

        if (failed.Contains(RuleCodes.MockLocation)) await Raise(AlertType.MockLocation, AlertSeverity.High, "Mock location signal", Explain(results, RuleCodes.MockLocation));
        if (failed.Contains(RuleCodes.ImageReuse) || failed.Contains(RuleCodes.ImageNearDuplicate) || failed.Contains(RuleCodes.IdenticalPumpScreen))
            await Raise(AlertType.SuspiciousImageReuse, AlertSeverity.High, "Possible photo re-use", Explain(results, RuleCodes.ImageReuse, RuleCodes.ImageNearDuplicate, RuleCodes.IdenticalPumpScreen));
        if (failed.Contains(RuleCodes.DeviceIntegrity)) await Raise(AlertType.DeviceIntegrity, AlertSeverity.Warning, "Device integrity signals", Explain(results, RuleCodes.DeviceIntegrity));
        if (type == OwnerType.Attendance && failed.Contains(RuleCodes.Geofence))
            await Raise(AlertType.AttendanceOutsideGeofence, AlertSeverity.Warning, "Attendance outside geofence", Explain(results, RuleCodes.Geofence));
        if (type == OwnerType.Visit && failed.Contains(RuleCodes.VisitLocationMismatch))
            await Raise(AlertType.VisitLocationAnomaly, AlertSeverity.Warning, "Visit location anomaly", Explain(results, RuleCodes.VisitLocationMismatch));
        if (type == OwnerType.Fuel)
        {
            if (failed.Contains(RuleCodes.DuplicateReceipt)) await Raise(AlertType.DuplicateReceipt, AlertSeverity.High, "Duplicate fuel receipt", Explain(results, RuleCodes.DuplicateReceipt));
            if (failed.Contains(RuleCodes.OdometerRollback)) await Raise(AlertType.OdometerRollback, AlertSeverity.High, "Odometer lower than previous reading", Explain(results, RuleCodes.OdometerRollback));
            if (failed.Contains(RuleCodes.QuantityAboveCapacity) || failed.Contains(RuleCodes.AbnormalQuantity))
                await Raise(AlertType.FuelQuantityAnomaly, AlertSeverity.Warning, "Fuel quantity anomaly", Explain(results, RuleCodes.QuantityAboveCapacity, RuleCodes.AbnormalQuantity));
        }

        var threshold = type == OwnerType.Fuel ? await settings.GetIntAsync(SettingKeys.FuelAlertThreshold, 60, employeeId, ct) : int.MaxValue;
        var high = level >= _o.AlertRiskLevel || score >= threshold;
        if (!high) return;
        var alertType = type == OwnerType.Fuel ? AlertType.FuelFraudRisk : type == OwnerType.Attendance ? AlertType.AttendanceOutsideGeofence : AlertType.VisitLocationAnomaly;
        var summary = $"{type} record needs review: risk {score} ({level}). Flags: {VerificationWriter.Flags(results)}";
        await Raise(alertType, level >= RiskLevel.RequiresManualReview ? AlertSeverity.Critical : AlertSeverity.High, $"High-risk {type} entry", summary);
        foreach (var manager in await EmployeeDirectory.ManagersToNotifyAsync(cn, tx, employeeId, ct))
            await OpsWriter.NotifyAsync(cn, tx, manager, $"Review needed: {type}", summary, "Verification", type, id, ct);
    }

    private static string Explain(IEnumerable<RuleResult> results, params string[] codes) =>
        string.Join(" ", results.Where(r => !r.Passed && codes.Contains(r.RuleCode)).Select(r => r.Explanation));
}
