using Orient.Application.Common;
using Orient.Application.Evidence;
using Orient.Application.Security;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Services;

namespace Orient.Tests.Unit;

public class PasswordPolicyTests
{
    [Theory]
    [InlineData("Strong#Pass1", 0)]
    [InlineData("short1#A", 0)]
    [InlineData("alllower#1", 1)]          // no upper
    [InlineData("NoDigits#Here", 1)]       // no digit
    [InlineData("NoSpecial123", 1)]        // no special
    [InlineData("Ab1#", 1)]                // too short
    public void Character_classes_and_length(string password, int expectedProblems) =>
        Assert.Equal(expectedProblems, PasswordPolicy.Check(password, 8, "EMP001").Count);

    [Fact]
    public void Must_not_contain_employee_code_case_insensitive() =>
        Assert.Contains(PasswordPolicy.Check("xEmp001#Abc9", 8, "EMP001"), p => p.Contains("employee code"));

    [Fact]
    public void Minimum_length_setting_is_respected_but_never_below_8()
    {
        Assert.NotEmpty(PasswordPolicy.Check("Strong#Pass1", 14, "X"));
        Assert.NotEmpty(PasswordPolicy.Check("Ab#1xyz", 4, "X"));
    }
}

public class DataScopeRulesTests
{
    private static CallerContext Caller(string scope, params string[] perms) => new()
    {
        EmployeeId = 10, DeviceId = Guid.NewGuid(), DepartmentId = 5, DataScope = scope, Permissions = perms.ToHashSet()
    };

    [Fact]
    public void Own_records_are_always_accessible() =>
        Assert.True(DataScopeRules.CanAccess(Caller("self"), new EmployeeScopeInfo(10, 5, null, true), Permissions.TrackingViewHistory));

    [Theory]
    [InlineData("all", 99, null, true)]
    [InlineData("dept", 5, null, true)]
    [InlineData("dept", 6, null, false)]
    [InlineData("team", 6, 10, true)]
    [InlineData("team", 5, 11, false)]
    [InlineData("self", 5, 10, false)]
    public void Scope_decides_access_to_other_employees(string scope, int subjectDept, int? subjectManager, bool expected) =>
        Assert.Equal(expected, DataScopeRules.CanAccess(Caller(scope, Permissions.TrackingViewHistory), new EmployeeScopeInfo(20, subjectDept, subjectManager, true), Permissions.TrackingViewHistory));

    [Fact]
    public void Permission_is_required_even_with_all_scope() =>
        Assert.False(DataScopeRules.CanAccess(Caller("all"), new EmployeeScopeInfo(20, 5, null, true), Permissions.TrackingViewHistory));

    [Fact]
    public void Broadest_scope_wins() => Assert.Equal("dept", DataScopeRules.Broadest(new[] { "self", "team", "dept" }));
}

public class DevicePolicyTests
{
    private static readonly DeviceRegistrationSettings Restricted = new(true, true, 1);

    [Fact]
    public void First_device_is_auto_approved() =>
        Assert.Equal(DeviceDecisionKind.RegisterApproved, DevicePolicy.Decide(Guid.NewGuid(), 1, null, Array.Empty<DeviceRow>(), Restricted));

    [Fact]
    public void Device_bound_to_another_employee_is_refused()
    {
        var id = Guid.NewGuid();
        Assert.Equal(DeviceDecisionKind.BoundToOtherEmployee, DevicePolicy.Decide(id, 1, new DeviceRow(id, 2, DeviceStatus.Approved), Array.Empty<DeviceRow>(), Restricted));
    }

    [Fact]
    public void Limit_reached_registers_pending()
    {
        var existing = new[] { new DeviceRow(Guid.NewGuid(), 1, DeviceStatus.Approved) };
        Assert.Equal(DeviceDecisionKind.RegisterPendingLimitReached, DevicePolicy.Decide(Guid.NewGuid(), 1, null, existing, Restricted));
    }

    [Fact]
    public void Replacement_after_revocation_needs_approval()
    {
        var existing = new[] { new DeviceRow(Guid.NewGuid(), 1, DeviceStatus.Revoked) };
        Assert.Equal(DeviceDecisionKind.RegisterPending, DevicePolicy.Decide(Guid.NewGuid(), 1, null, existing, Restricted));
    }

    [Fact]
    public void Revoked_and_blocked_devices_are_rejected()
    {
        var id = Guid.NewGuid();
        Assert.Equal(DeviceDecisionKind.Revoked, DevicePolicy.Decide(id, 1, new DeviceRow(id, 1, DeviceStatus.Blocked), Array.Empty<DeviceRow>(), Restricted));
    }

    [Fact]
    public void Without_auto_approval_every_device_waits() =>
        Assert.Equal(DeviceDecisionKind.RegisterPending, DevicePolicy.Decide(Guid.NewGuid(), 1, null, Array.Empty<DeviceRow>(), new DeviceRegistrationSettings(false, true, 1)));
}

public class RequestValidatorTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);

    private static FuelSubmitRequest Fuel(string odo = "12345", string rate = "94.72", string qty = "21.12", string amount = "2000.49") => new()
    {
        FuelTransactionId = Guid.NewGuid(), VehicleNumber = new OcrValue { FinalValue = "dl 3c ab-1234" }, Odometer = new OcrValue { FinalValue = odo },
        FuelType = FuelType.Petrol, Rate = new OcrValue { FinalValue = rate }, Quantity = new OcrValue { FinalValue = qty }, Amount = new OcrValue { FinalValue = amount },
        BillNumber = new OcrValue { FinalValue = "inv/ 778-9" }, DeviceCaptureTimeUtc = Now.AddMinutes(-3)
    };

    [Fact]
    public void Fuel_values_are_parsed_and_normalised()
    {
        var p = RequestValidators.Validate(Fuel(), Now, 10_000_000, true);
        Assert.Equal("DL3CAB1234", p.VehicleNormalized);
        Assert.Equal(12345, p.OdometerKm);
        Assert.Equal(2000.49m, p.Amount);
        Assert.Equal("INV7789", p.BillNormalized);
    }

    [Theory]
    [InlineData("12.5", "94.72", "21.12", "2000.49")]   // fractional odometer
    [InlineData("100", "-1", "21.12", "2000.49")]      // negative rate
    [InlineData("100", "94.725", "21.12", "2000.49")]  // 3 decimals in rate
    [InlineData("100", "94.72", "0", "2000.49")]       // zero quantity
    public void Invalid_fuel_values_are_rejected(string odo, string rate, string qty, string amount)
    {
        var ex = Assert.Throws<OrientApiException>(() => RequestValidators.Validate(Fuel(odo, rate, qty, amount), Now, 10_000_000, true));
        Assert.Equal(ErrorCodes.ValidationFailed, ex.Code);
    }

    [Fact]
    public void Corrections_need_a_reason_when_configured()
    {
        var req = Fuel() with { Odometer = new OcrValue { FinalValue = "12345", DetectedText = "12845", WasCorrected = true } };
        Assert.Throws<OrientApiException>(() => RequestValidators.Validate(req, Now, 10_000_000, true));
        RequestValidators.Validate(req, Now, 10_000_000, false);
    }

    [Fact]
    public void Evidence_kind_must_belong_to_the_owner_type()
    {
        var req = new AttendanceSubmitRequest
        {
            AttendanceId = Guid.NewGuid(), Category = AttendanceCategory.Office, DeviceCaptureTimeUtc = Now,
            Evidence = new[] { new EvidenceRef { EvidenceId = Guid.NewGuid(), Kind = EvidenceKind.FuelOdometer, Sha256 = new string('a', 64), SizeBytes = 10, CapturedUtc = Now } }
        };
        var ex = Assert.Throws<OrientApiException>(() => RequestValidators.Validate(req, Now, 1000));
        Assert.Contains(ex.Errors!.Keys, k => k == "evidence[0].kind");
    }

    [Fact]
    public void Absurd_times_and_coordinates_are_rejected()
    {
        var req = new AttendanceSubmitRequest
        {
            AttendanceId = Guid.NewGuid(), Category = AttendanceCategory.Office, DeviceCaptureTimeUtc = Now.AddDays(3),
            Location = new GeoFix { Latitude = 0, Longitude = 0, FixTimeUtc = Now }
        };
        var ex = Assert.Throws<OrientApiException>(() => RequestValidators.Validate(req, Now, 1000));
        Assert.Contains("deviceCaptureTimeUtc", ex.Errors!.Keys);
        Assert.Contains("location.latitude", ex.Errors!.Keys);
    }

    [Fact]
    public void Gps_point_plausibility()
    {
        Assert.Null(RequestValidators.GpsPointRejectReason(new GpsPointDto { Latitude = 28.6, Longitude = 77.2, DeviceCaptureTimeUtc = Now }, Now));
        Assert.Equal("CAPTURE_TIME_IN_FUTURE", RequestValidators.GpsPointRejectReason(new GpsPointDto { DeviceCaptureTimeUtc = Now.AddDays(2) }, Now));
        Assert.Equal("INVALID_EVENT_TYPE", RequestValidators.GpsPointRejectReason(new GpsPointDto { EventType = (TrackingEventType)99, DeviceCaptureTimeUtc = Now }, Now));
    }

    [Fact]
    public void Planned_time_must_be_hh_mm()
    {
        Assert.Equal(new TimeSpan(9, 5, 0), RequestValidators.ParsePlannedTime("09:05"));
        Assert.Null(RequestValidators.ParsePlannedTime(null));
        Assert.Equal(TimeSpan.MinValue, RequestValidators.ParsePlannedTime("9am"));
    }
}

public class EvidencePolicyTests
{
    [Fact]
    public void Receipt_pdf_accepts_only_pdf_and_selfies_only_images()
    {
        Assert.Equal(new[] { EvidenceFileFamily.Pdf }, EvidencePolicy.AllowedFamilies(EvidenceKind.FuelReceiptPdf));
        Assert.Equal(new[] { EvidenceFileFamily.Image }, EvidencePolicy.AllowedFamilies(EvidenceKind.AttendanceSelfie));
        Assert.Contains(EvidenceFileFamily.Audio, EvidencePolicy.AllowedFamilies(EvidenceKind.VisitVoiceNote));
        Assert.True(EvidencePolicy.IsAllowedFor(OwnerType.DutySession, EvidenceKind.DutyStartSelfie));
        Assert.False(EvidencePolicy.IsAllowedFor(OwnerType.Attendance, EvidenceKind.FuelSelfie));
    }

    [Fact]
    public void Sha256_format()
    {
        Assert.True(EvidencePolicy.IsSha256Hex(EvidencePolicy.NormalizeSha256(new string('A', 64))));
        Assert.False(EvidencePolicy.IsSha256Hex(new string('g', 64)));
        Assert.False(EvidencePolicy.IsSha256Hex(new string('a', 63)));
    }
}

public class ReportCsvAndTimeTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=cmd|' /C calc'!A0", "'=cmd|' /C calc'!A0")]
    [InlineData("-12.5", "-12.5")]
    public void Csv_cells_are_escaped_and_formula_injection_is_neutralised(string input, string expected) =>
        Assert.Equal(expected, ReportService.Cell(input));

    [Fact]
    public void Local_to_utc_round_trips_for_ist()
    {
        var clock = new SystemClock("India Standard Time");
        var utc = clock.LocalToUtc(new DateTime(2026, 11, 18, 21, 0, 0));
        Assert.Equal(new DateTime(2026, 11, 18, 15, 30, 0), utc);
        Assert.Equal(new TimeSpan(21, 0, 0), BusinessTime.ParseTime("21:00", TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromHours(8), BusinessTime.ParseTime("bad", TimeSpan.FromHours(8)));
    }
}
