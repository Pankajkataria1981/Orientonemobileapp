using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Verification;

namespace Orient.Tests.Integration.Api;

[Collection(ApiCollection.Name)]
public sealed class IngestionTests(ApiFixture f)
{
    [Fact]
    public async Task Attendance_submit_is_idempotent_on_the_client_guid()
    {
        var s = await f.NewSessionAsync();
        var req = TestData.Attendance();
        var first = await s.Http.PostJson("api/v1/attendance", req);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var r1 = await first.Read<SubmitResult>();
        Assert.False(r1.AlreadyExisted);
        Assert.Equal(VerificationStatus.UnderVerification, r1.Status); // no evidence declared ⇒ ready for the worker

        var second = await s.Http.PostJson("api/v1/attendance", req);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True((await second.Read<SubmitResult>()).AlreadyExisted);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAttendance WHERE AttendanceID = @id", new { id = req.AttendanceId }));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppActivityTimeline WHERE ReferenceID = @id", new { id = req.AttendanceId }));
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSyncAudit WHERE EmployeeID = @e AND Endpoint = 'attendance'", new { e = s.EmployeeId }) >= 2);

        var other = await f.NewSessionAsync();
        var conflict = await other.Http.PostJson("api/v1/attendance", req);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var mine = await (await s.Http.GetAsync("api/v1/attendance/mine")).Read<List<AttendanceDto>>();
        Assert.Contains(mine, a => a.AttendanceId == req.AttendanceId);
    }

    [Fact]
    public async Task Invalid_attendance_is_rejected_with_validation_details()
    {
        var s = await f.NewSessionAsync();
        var bad = TestData.Attendance() with { Location = TestData.Fix(lat: 123), DeviceCaptureTimeUtc = DateTime.UtcNow.AddDays(5) };
        var resp = await s.Http.PostJson("api/v1/attendance", bad);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(ErrorCodes.ValidationFailed, await resp.CodeAsync());
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("deviceCaptureTimeUtc", body);

        var mock = TestData.Attendance() with { Location = TestData.Fix() with { IsMock = true } };
        var blocked = await s.Http.PostJson("api/v1/attendance", mock);
        Assert.Equal((HttpStatusCode)422, blocked.StatusCode);
        Assert.Equal(ErrorCodes.MockLocationBlocked, await blocked.CodeAsync());
    }

    [Fact]
    public async Task Evidence_upload_verifies_hash_and_rejects_malicious_files()
    {
        var s = await f.NewSessionAsync();
        var jpeg = TestData.Jpeg(1001);
        var exe = Encoding.ASCII.GetBytes("MZ\u0090\0\u0003\0\0\0This program cannot be run in DOS mode.").Concat(new byte[200]).ToArray();
        var selfie = TestData.Evidence(EvidenceKind.AttendanceSelfie, jpeg);
        var req = TestData.Attendance(evidence: new[] { selfie });
        var submit = await (await s.Http.PostJson("api/v1/attendance", req)).Read<SubmitResult>();
        Assert.Equal(VerificationStatus.Received, submit.Status);
        Assert.Equal(new[] { selfie.EvidenceId }, submit.MissingEvidenceIds);

        // tampered bytes ≠ declared hash
        var tampered = (byte[])jpeg.Clone();
        tampered[^10] ^= 0xFF;
        var mismatch = await s.Http.PutAsync($"api/v1/evidence/{selfie.EvidenceId}", TestData.Upload(selfie, OwnerType.Attendance, req.AttendanceId, tampered));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Equal(ErrorCodes.EvidenceHashMismatch, await mismatch.CodeAsync());

        // exe renamed .jpg (declared with its own hash so only the content check can catch it)
        var exeRef = TestData.Evidence(EvidenceKind.AttendanceSelfie, exe);
        var req2 = TestData.Attendance(evidence: new[] { exeRef });
        await s.Http.PostJson("api/v1/attendance", req2);
        var exeUpload = await s.Http.PutAsync($"api/v1/evidence/{exeRef.EvidenceId}", TestData.Upload(exeRef, OwnerType.Attendance, req2.AttendanceId, exe, "selfie.jpg"));
        Assert.Equal(HttpStatusCode.BadRequest, exeUpload.StatusCode);
        Assert.Equal(ErrorCodes.EvidenceInvalidFile, await exeUpload.CodeAsync());

        // PDF with JavaScript as a fuel receipt
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog /OpenAction 2 0 R >> endobj\n2 0 obj << /S /JavaScript /JS (app.alert('x')) >> endobj\n%%EOF");
        var pdfRef = TestData.Evidence(EvidenceKind.FuelReceiptPdf, pdf, "application/pdf");
        var fuel = Fuel(Guid.NewGuid(), "DL01AB" + Random.Shared.Next(1000, 9999), 1000, 100m, 10m, 1000m, null) with { Evidence = new[] { pdfRef } };
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/fuel", fuel)).StatusCode);
        var pdfUpload = await s.Http.PutAsync($"api/v1/evidence/{pdfRef.EvidenceId}", TestData.Upload(pdfRef, OwnerType.Fuel, fuel.FuelTransactionId, pdf, "receipt.pdf"));
        Assert.Equal(HttpStatusCode.BadRequest, pdfUpload.StatusCode);
        Assert.Equal(ErrorCodes.EvidenceInvalidFile, await pdfUpload.CodeAsync());

        // undeclared evidence id
        var undeclared = await s.Http.PutAsync($"api/v1/evidence/{Guid.NewGuid()}", TestData.Upload(selfie, OwnerType.Attendance, req.AttendanceId, jpeg));
        Assert.Equal(ErrorCodes.EvidenceUnknown, await undeclared.CodeAsync());

        // genuine upload completes the owner (Received → UnderVerification), re-upload is idempotent
        var ok = await s.Http.PutAsync($"api/v1/evidence/{selfie.EvidenceId}", TestData.Upload(selfie, OwnerType.Attendance, req.AttendanceId, jpeg));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var result = await ok.Read<EvidenceUploadResult>();
        Assert.True(result.OwnerComplete);
        Assert.False(result.AlreadyExisted);
        Assert.Equal(selfie.Sha256, result.Sha256);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT VerificationStatus FROM dbo.AppAttendance WHERE AttendanceID = @id", new { id = req.AttendanceId }));
        Assert.NotNull(await f.ScalarAsync<long?>("SELECT PerceptualHash FROM dbo.AppEvidence WHERE EvidenceID = @id", new { id = selfie.EvidenceId }));
        var again = await (await s.Http.PutAsync($"api/v1/evidence/{selfie.EvidenceId}", TestData.Upload(selfie, OwnerType.Attendance, req.AttendanceId, jpeg))).Read<EvidenceUploadResult>();
        Assert.True(again.AlreadyExisted);

        var status = await (await s.Http.PostJson("api/v1/sync/status", new SyncStatusRequest { Items = new[] { new SyncStatusQuery { OwnerType = OwnerType.Attendance, Id = req.AttendanceId } } }))
            .Read<SyncStatusResponse>();
        Assert.True(status.Items[0].Exists);
        Assert.Empty(status.Items[0].MissingEvidenceIds);
    }

    [Fact]
    public async Task Gps_batch_is_idempotent_and_late_points_never_overwrite_the_last_location()
    {
        var s = await f.NewSessionAsync();
        var now = DateTime.UtcNow;
        GpsPointDto P(DateTime at, double lat) => new() { GpsEventId = Guid.NewGuid(), Latitude = lat, Longitude = 77.2, AccuracyMeters = 10, DeviceCaptureTimeUtc = at, FixTimeUtc = at, BatteryPercent = 70 };
        var t1 = P(now.AddMinutes(-10), 28.61);
        var t2 = P(now.AddMinutes(-5), 28.62);
        var b1 = await (await s.Http.PostJson("api/v1/tracking/gps-batch", new GpsBatchRequest { BatchId = Guid.NewGuid(), Points = new[] { t1, t2 } })).Read<GpsBatchResponse>();
        Assert.Equal(2, b1.Inserted);

        var old = P(now.AddMinutes(-30), 28.50);
        var bad = new GpsPointDto { GpsEventId = Guid.NewGuid(), EventType = TrackingEventType.Location, DeviceCaptureTimeUtc = now }; // location without coordinates
        var b2Resp = await s.Http.PostJson("api/v1/tracking/gps-batch", new GpsBatchRequest { BatchId = Guid.NewGuid(), Points = new[] { t2, old, bad } });
        Assert.Equal(HttpStatusCode.OK, b2Resp.StatusCode);
        var b2 = await b2Resp.Read<GpsBatchResponse>();
        Assert.Equal(1, b2.Inserted);
        Assert.Equal(1, b2.Duplicates);
        Assert.Contains(t2.GpsEventId, b2.AcceptedIds);
        Assert.Contains(old.GpsEventId, b2.AcceptedIds);
        Assert.Contains(bad.GpsEventId, b2.RejectedIds);

        Assert.Equal(t2.GpsEventId, await f.ScalarAsync<Guid>("SELECT GPSEventID FROM dbo.AppEmployeeLastLocation WHERE EmployeeID = @e", new { e = s.EmployeeId }));
        Assert.Equal(3, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppEmployeeGPSLog WHERE EmployeeID = @e", new { e = s.EmployeeId }));

        var route = await (await s.Http.GetAsync($"api/v1/tracking/route?fromUtc={now.AddHours(-1):O}&toUtc={now:O}")).Read<RouteResponse>();
        Assert.Equal(3, route.Points.Count);
    }

    [Fact]
    public async Task Duty_start_end_and_overlap_prevention()
    {
        var s = await f.NewSessionAsync();
        DutyStartRequest Start() => new() { DutySessionId = Guid.NewGuid(), DeviceStartTimeUtc = DateTime.UtcNow.AddMinutes(-1), Location = TestData.Fix(), TrackingIntervalSeconds = 300 };
        Assert.Equal(HttpStatusCode.NoContent, (await s.Http.GetAsync("api/v1/duty/current")).StatusCode);

        var a = Start();
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/duty/start", a)).StatusCode);
        Assert.True((await (await s.Http.PostJson("api/v1/duty/start", a)).Read<SubmitResult>()).AlreadyExisted);

        var overlap = await s.Http.PostJson("api/v1/duty/start", Start());
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        Assert.Equal(ErrorCodes.DutyAlreadyActive, await overlap.CodeAsync());

        var current = await (await s.Http.GetAsync("api/v1/duty/current")).Read<DutySessionDto>();
        Assert.Equal(a.DutySessionId, current.DutySessionId);

        var unknownEnd = await s.Http.PostJson("api/v1/duty/end", new DutyEndRequest { DutySessionId = Guid.NewGuid(), DeviceEndTimeUtc = DateTime.UtcNow });
        Assert.Equal(ErrorCodes.NoActiveDuty, await unknownEnd.CodeAsync());

        var end = new DutyEndRequest { DutySessionId = a.DutySessionId, DeviceEndTimeUtc = DateTime.UtcNow, Location = TestData.Fix() };
        Assert.False((await (await s.Http.PostJson("api/v1/duty/end", end)).Read<SubmitResult>()).AlreadyExisted);
        Assert.True((await (await s.Http.PostJson("api/v1/duty/end", end)).Read<SubmitResult>()).AlreadyExisted);
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT Status FROM dbo.AppDutySession WHERE DutySessionID = @id", new { id = a.DutySessionId }));

        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/duty/start", Start())).StatusCode);
    }

    [Fact]
    public async Task Visit_lifecycle_create_checkin_activity_checkout()
    {
        var s = await f.NewSessionAsync();
        var masters = await (await s.Http.GetAsync("api/v1/visits/masters")).Read<VisitMastersDto>();
        Assert.NotEmpty(masters.VisitTypes);
        var visitId = Guid.NewGuid();
        var create = new VisitCreateRequest { VisitId = visitId, VisitTypeId = masters.VisitTypes[0].Id, PartyName = "Integration Test Party", DeviceCreatedUtc = DateTime.UtcNow.AddMinutes(-30),
            PlannedLatitude = 28.6139, PlannedLongitude = 77.2090 };
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/visits", create)).StatusCode);
        Assert.True((await (await s.Http.PostJson("api/v1/visits", create)).Read<SubmitResult>()).AlreadyExisted);

        var checkoutTooEarly = await s.Http.PostJson($"api/v1/visits/{visitId}/check-out", new VisitCheckOutRequest { VisitId = visitId, DeviceCheckOutUtc = DateTime.UtcNow, Outcome = VisitOutcome.Successful });
        Assert.Equal(HttpStatusCode.Conflict, checkoutTooEarly.StatusCode);

        var selfie = TestData.Evidence(EvidenceKind.VisitCheckInSelfie, TestData.Jpeg(2002));
        var checkIn = await (await s.Http.PostJson($"api/v1/visits/{visitId}/check-in", new VisitCheckInRequest
        { VisitId = visitId, DeviceCheckInUtc = DateTime.UtcNow.AddMinutes(-20), Location = TestData.Fix(at: DateTime.UtcNow.AddMinutes(-20)), Evidence = new[] { selfie } })).Read<SubmitResult>();
        Assert.Equal(new[] { selfie.EvidenceId }, checkIn.MissingEvidenceIds);

        var activity = new VisitActivityRequest { ActivityId = Guid.NewGuid(), VisitId = visitId, DeviceCapturedUtc = DateTime.UtcNow.AddMinutes(-10), Notes = "Discussed order",
            Checklist = new[] { new ChecklistItemDto { Item = "Stock checked", Done = true }, new ChecklistItemDto { Item = "Payment collected", Done = false } } };
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson($"api/v1/visits/{visitId}/activity", activity)).StatusCode);
        Assert.True((await (await s.Http.PostJson($"api/v1/visits/{visitId}/activity", activity)).Read<SubmitResult>()).AlreadyExisted);
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppVisitChecklistResult WHERE VisitID = @visitId", new { visitId }));

        var checkout = await (await s.Http.PostJson($"api/v1/visits/{visitId}/check-out", new VisitCheckOutRequest
        { VisitId = visitId, DeviceCheckOutUtc = DateTime.UtcNow.AddMinutes(-1), Location = TestData.Fix(), Outcome = VisitOutcome.Successful, FollowUpRequired = true,
          FollowUpDateUtc = DateTime.UtcNow.AddDays(2), NextAction = "Deliver" })).Read<SubmitResult>();
        Assert.Equal(VerificationStatus.Received, checkout.Status); // selfie still missing

        var up = await s.Http.PutAsync($"api/v1/evidence/{selfie.EvidenceId}", TestData.Upload(selfie, OwnerType.Visit, visitId, TestData.Jpeg(2002)));
        Assert.True((await up.Read<EvidenceUploadResult>()).OwnerComplete);
        var details = await (await s.Http.GetAsync($"api/v1/visits/{visitId}")).Read<VisitDto>();
        Assert.Equal(VisitStatus.Completed, details.Status);
        Assert.Equal(VerificationStatus.UnderVerification, details.Verification);
        Assert.Equal(19, details.DurationMinutes);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppVisitFollowUp WHERE VisitID = @visitId", new { visitId }));

        // Security review L-08: activity captured while the visit was open but uploaded late is accepted ...
        var late = new VisitActivityRequest { ActivityId = Guid.NewGuid(), VisitId = visitId, DeviceCapturedUtc = DateTime.UtcNow.AddMinutes(-5), Notes = "Synced late" };
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson($"api/v1/visits/{visitId}/activity", late)).StatusCode);
        // ... activity recorded after check-out is refused ...
        var after = new VisitActivityRequest { ActivityId = Guid.NewGuid(), VisitId = visitId, DeviceCapturedUtc = DateTime.UtcNow, Notes = "Added after leaving" };
        var refused = await s.Http.PostJson($"api/v1/visits/{visitId}/activity", after);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        // ... and nothing can be added once the visit is verified.
        await f.ExecAsync("UPDATE dbo.AppVisitMaster SET VerificationStatus = 2 WHERE VisitID = @visitId", new { visitId });
        var afterApproval = new VisitActivityRequest { ActivityId = Guid.NewGuid(), VisitId = visitId, DeviceCapturedUtc = DateTime.UtcNow.AddMinutes(-4), Notes = "Changed contact" };
        Assert.Equal(HttpStatusCode.Conflict, (await s.Http.PostJson($"api/v1/visits/{visitId}/activity", afterApproval)).StatusCode);
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppVisitActivity WHERE VisitID = @visitId", new { visitId }));
    }

    internal static FuelSubmitRequest Fuel(Guid id, string vehicle, long odometer, decimal rate, decimal qty, decimal amount, string? bill, DateTime? at = null,
        int? vehicleId = null) => new()
    {
        FuelTransactionId = id, VehicleId = vehicleId, VehicleNumber = TestData.Ocr(vehicle), Odometer = TestData.Ocr(odometer.ToString()), FuelType = FuelType.Petrol,
        Rate = TestData.Ocr(rate.ToString(System.Globalization.CultureInfo.InvariantCulture)), Quantity = TestData.Ocr(qty.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        Amount = TestData.Ocr(amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), BillNumber = bill is null ? null : TestData.Ocr(bill),
        DeviceCaptureTimeUtc = at ?? DateTime.UtcNow.AddMinutes(-2), Location = TestData.Fix(at: (at ?? DateTime.UtcNow).AddMinutes(-2)), FuelStationName = "Test Station"
    };

    [Fact]
    public async Task Fuel_mismatch_duplicate_receipt_and_odometer_rollback_are_flagged()
    {
        var s = await f.NewSessionAsync();
        var reg = "MH12IT" + Random.Shared.Next(1000, 9999);
        var vehicleId = await f.ScalarAsync<int>("""
            INSERT dbo.AppVehicleMaster (RegistrationNumber, RegistrationNormalized, FuelType, TankCapacity, ExpectedEfficiency)
            OUTPUT inserted.VehicleID VALUES (@reg, @reg, 1, 45, 15);
            """, new { reg });
        await f.ExecAsync("INSERT dbo.AppVehicleAssignment (VehicleID, EmployeeID, FromDateLocal) VALUES (@v, @e, DATEADD(DAY, -30, CAST(GETDATE() AS DATE)))", new { v = vehicleId, e = s.EmployeeId });
        var vehicles = await (await s.Http.GetAsync("api/v1/fuel/vehicles")).Read<List<VehicleDto>>();
        Assert.Contains(vehicles, v => v.VehicleId == vehicleId);

        var bill = "INV-" + Guid.NewGuid().ToString("N")[..8];
        var first = Fuel(Guid.NewGuid(), reg, 10_000, 100m, 20m, 2000m, bill, DateTime.UtcNow.AddDays(-2), vehicleId);
        var r1 = await (await s.Http.PostJson("api/v1/fuel", first)).Read<SubmitResult>();
        Assert.DoesNotContain("RATE_AMOUNT_MISMATCH", r1.Warnings);
        var odo = await s.Http.GetAsync($"api/v1/fuel/vehicles/{vehicleId}/last-odometer");
        Assert.Equal("10000", await odo.Content.ReadAsStringAsync());

        // later refill: odometer lower, same bill number, amount ≠ rate × quantity
        var second = Fuel(Guid.NewGuid(), reg, 9_000, 100m, 20m, 2500m, bill.ToLowerInvariant(), DateTime.UtcNow.AddMinutes(-5), vehicleId);
        var resp = await s.Http.PostJson("api/v1/fuel", second);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var r2 = await resp.Read<SubmitResult>();
        Assert.Contains("RATE_AMOUNT_MISMATCH", r2.Warnings);
        Assert.Contains("DUPLICATE_RECEIPT", r2.Warnings);
        Assert.Contains("ODOMETER_ROLLBACK", r2.Warnings);
        Assert.Equal(-500m, await f.ScalarAsync<decimal>("SELECT AmountDifference FROM dbo.AppFuelTransaction WHERE FuelTransactionID = @id", new { id = second.FuelTransactionId }));
        Assert.Equal(10_000L, await f.ScalarAsync<long>("SELECT PreviousOdometerKm FROM dbo.AppFuelTransaction WHERE FuelTransactionID = @id", new { id = second.FuelTransactionId }));

        // the verification worker finalises: Flagged (never "fraud"), one fraud alert per failed rule, operational alerts raised
        var processor = f.Factory.Services.GetRequiredService<VerificationProcessor>();
        await processor.ProcessAsync(OwnerType.Fuel, second.FuelTransactionId, CancellationToken.None);
        Assert.Equal((int)VerificationStatus.Flagged, await f.ScalarAsync<int>("SELECT VerificationStatus FROM dbo.AppFuelTransaction WHERE FuelTransactionID = @id", new { id = second.FuelTransactionId }));
        var codes = (await f.ScalarAsync<string>("""
            SELECT STUFF((SELECT ',' + RuleCode FROM dbo.AppFuelFraudAlert WHERE FuelTransactionID = @id ORDER BY RuleCode FOR XML PATH('')), 1, 1, '')
            """, new { id = second.FuelTransactionId })).Split(',');
        Assert.Contains("RATE_AMOUNT_MISMATCH", codes);
        Assert.Contains("DUPLICATE_RECEIPT", codes);
        Assert.Contains("ODOMETER_ROLLBACK", codes);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE ReferenceID = @id AND AlertType = 11", new { id = second.FuelTransactionId }));
        Assert.Equal(first.FuelTransactionId, await f.ScalarAsync<Guid>("SELECT RelatedFuelTransactionID FROM dbo.AppFuelFraudAlert WHERE FuelTransactionID = @id AND RuleCode = 'DUPLICATE_RECEIPT'",
            new { id = second.FuelTransactionId }));

        var mine = await (await s.Http.GetAsync("api/v1/fuel/mine")).Read<List<FuelTransactionDto>>();
        var dto = mine.Single(m => m.FuelTransactionId == second.FuelTransactionId);
        Assert.Equal(VerificationStatus.Flagged, dto.Status);
        Assert.Contains("ODOMETER_ROLLBACK", dto.Flags);
    }

    [Fact]
    public async Task Deferred_receipt_can_be_attached_later()
    {
        var s = await f.NewSessionAsync();
        var tx = Fuel(Guid.NewGuid(), "KA01IT" + Random.Shared.Next(1000, 9999), 5000, 100m, 10m, 1000m, null) with { ReceiptDeferred = true };
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/fuel", tx)).StatusCode);
        var pending = (await (await s.Http.GetAsync("api/v1/fuel/mine")).Read<List<FuelTransactionDto>>()).Single(x => x.FuelTransactionId == tx.FuelTransactionId);
        Assert.True(pending.ReceiptPending);
        Assert.NotNull(pending.ReceiptDueUtc);

        var photo = TestData.Evidence(EvidenceKind.FuelReceiptPhoto, TestData.Jpeg(3003));
        var attach = new FuelReceiptAttachRequest { FuelTransactionId = tx.FuelTransactionId, BillNumber = TestData.Ocr("R-" + Guid.NewGuid().ToString("N")[..6]),
            DeviceCaptureTimeUtc = DateTime.UtcNow, Evidence = new[] { photo } };
        var r = await (await s.Http.PostJson($"api/v1/fuel/{tx.FuelTransactionId}/receipt", attach)).Read<SubmitResult>();
        Assert.Equal(new[] { photo.EvidenceId }, r.MissingEvidenceIds);
        Assert.True((await (await s.Http.PostJson($"api/v1/fuel/{tx.FuelTransactionId}/receipt", attach)).Read<SubmitResult>()).AlreadyExisted);
        await s.Http.PutAsync($"api/v1/evidence/{photo.EvidenceId}", TestData.Upload(photo, OwnerType.Fuel, tx.FuelTransactionId, TestData.Jpeg(3003)));
        var after = (await (await s.Http.GetAsync("api/v1/fuel/mine")).Read<List<FuelTransactionDto>>()).Single(x => x.FuelTransactionId == tx.FuelTransactionId);
        Assert.False(after.ReceiptPending);
    }
}
