using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Application.Leave;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Enterprise;
using Orient.Mobile.Services.Sync;
using P = Orient.Domain.Permissions;

namespace Orient.Mobile.ViewModels;

/// <summary>Localised texts for leave rule violations (codes from Orient.Application.Leave.LeaveErrorCodes).</summary>
public static class LeaveText
{
    public static string Error(LeaveValidationError e, LeaveRuleSettings s, LeaveValidationResult r)
    {
        string D(DateOnly d) => d.ToString("dd MMM yyyy", LocalizationManager.Instance.Culture);
        return e.Code switch
        {
            LeaveErrorCodes.TooManyDays => LocalizationManager.F("LeaveErr_TooManyDays", s.MaxDaysPerRequest ?? LeaveCalculator.MaxSpanDays),
            LeaveErrorCodes.ShortOutsideShift => LocalizationManager.F("LeaveErr_ShortOutsideShift", LeaveCalculator.FormatTime(s.ShiftStart), LeaveCalculator.FormatTime(s.ShiftEnd)),
            LeaveErrorCodes.ShortTooLong => LocalizationManager.F("LeaveErr_ShortTooLong", s.ShortLeaveMaximumHours.ToString("0.##", CultureInfo.InvariantCulture)),
            LeaveErrorCodes.ShortMonthlyLimit => LocalizationManager.F("LeaveErr_ShortMonthlyLimit", s.ShortLeaveMaxPerMonth),
            LeaveErrorCodes.BackdatedTooFar => LocalizationManager.F("LeaveErr_BackdatedTooFar", s.PolicyBackdatedMaxDays is int p ? Math.Min(p, s.LeaveMaxBackdatedDays) : s.LeaveMaxBackdatedDays),
            LeaveErrorCodes.AdvanceNoticeRequired => LocalizationManager.F("LeaveErr_AdvanceNoticeRequired", s.MinAdvanceDays),
            LeaveErrorCodes.ShortAdvanceNoticeRequired => LocalizationManager.F("LeaveErr_ShortAdvanceNoticeRequired", s.ShortLeaveMinAdvanceMinutes),
            LeaveErrorCodes.Overlap when r.Overlaps.Count > 0 => LocalizationManager.F("LeaveErr_Overlap",
                r.Overlaps[0].From == r.Overlaps[0].To ? D(r.Overlaps[0].From) : $"{D(r.Overlaps[0].From)} – {D(r.Overlaps[0].To)}"),
            _ => Known(e.Code) is string key ? LocalizationManager.T(key) : e.Message
        };
    }

    private static string? Known(string code) => code switch
    {
        LeaveErrorCodes.DayCountInvalid => "LeaveErr_DayCountInvalid",
        LeaveErrorCodes.ToDateUnresolvable => "LeaveErr_ToDateUnresolvable",
        LeaveErrorCodes.FromDateNotWorkingDay => "LeaveErr_FromNotWorkingDay",
        LeaveErrorCodes.FromDateLocked => "LeaveErr_FromDateLocked",
        LeaveErrorCodes.BackdatedNotAllowed => "LeaveErr_BackdatedNotAllowed",
        LeaveErrorCodes.ShortTimeMissing => "LeaveErr_ShortTimeMissing",
        LeaveErrorCodes.ShortEndBeforeStart => "LeaveErr_ShortEndBeforeStart",
        LeaveErrorCodes.ShortNonWorkingDay => "LeaveErr_ShortNonWorkingDay",
        LeaveErrorCodes.ShortBackdatedNotAllowed => "LeaveErr_ShortBackdatedNotAllowed",
        LeaveErrorCodes.ShortMultiDay => "LeaveErr_ShortMultiDay",
        _ => null
    };

    public static string Name(string en, string? hi) =>
        LocalizationManager.Instance.CurrentLanguage == "hi" && !string.IsNullOrWhiteSpace(hi) ? hi! : en;

    public static string State(LocalActionState s) => LocalizationManager.T("LeaveState_" + s);
}

// ====================================================================================================== apply

public sealed partial class LeaveApplyViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.LeaveApply;

    private readonly LeaveService _leave;
    private readonly SettingsService _settings;
    private readonly SessionService _session;
    private readonly SyncEngine _sync;
    private readonly CaptureService _capture;
    private LeaveMastersResponse? _masters;
    private LeaveCalendar _calendar = LeaveCalendar.Default;
    private List<ExistingLeave> _existing = new();
    private Guid _requestId = Guid.NewGuid();
    private LeaveValidationResult? _result;
    private LeaveRuleSettings _rules = new();
    private bool _loading;

    public LeaveApplyViewModel(LeaveService leave, SettingsService settings, SessionService session, SyncEngine sync, CaptureService capture)
    {
        _leave = leave;
        _settings = settings;
        _session = session;
        _sync = sync;
        _capture = capture;
    }

    public ObservableCollection<Option<LeaveKind>> Kinds { get; } = new();
    public ObservableCollection<Option<LeavePurposeDto>> Purposes { get; } = new();
    public ObservableCollection<Option<LeaveTypeDto>> Types { get; } = new();
    public ObservableCollection<Option<MarriageFor>> MarriageOptions { get; } = new();

    [ObservableProperty] private bool _hasMasters;
    [ObservableProperty] private string? _mastersInfo;
    [ObservableProperty] private string? _identityName;
    [ObservableProperty] private string? _identityCode;
    [ObservableProperty] private string? _identityDepartment;
    [ObservableProperty] private string? _identityDesignation;
    [ObservableProperty] private string? _identityManager;

    [ObservableProperty] private Option<LeaveKind>? _selectedKind;
    [ObservableProperty] private Option<LeavePurposeDto>? _selectedPurpose;
    [ObservableProperty] private Option<LeaveTypeDto>? _selectedType;
    [ObservableProperty] private Option<MarriageFor>? _selectedMarriageFor;
    [ObservableProperty] private DateTime _shortDate = DateTime.Today;
    [ObservableProperty] private TimeSpan _fromTime = new(10, 0, 0);
    [ObservableProperty] private TimeSpan _toTime = new(11, 0, 0);
    [ObservableProperty] private string _dayCountText = "1";
    [ObservableProperty] private DateTime _fromDate = DateTime.Today;
    [ObservableProperty] private bool _fromDateEditable = true;
    [ObservableProperty] private DateTime _minimumDate = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime _maximumDate = DateTime.Today.AddDays(365);
    [ObservableProperty] private string? _computedText;
    [ObservableProperty] private string? _validationText;
    [ObservableProperty] private string _remarks = "";
    [ObservableProperty] private PickedAttachment? _attachment;

    public bool IsShort => SelectedKind?.Value == LeaveKind.Short;
    public bool IsFullDay => !IsShort;
    public bool ShowMarriageFor => SelectedPurpose?.Value.ShowMarriageFor == true;
    public bool AllowsAttachment => SelectedPurpose?.Value.AllowsAttachment == true;
    public bool AttachmentRestricted => SelectedPurpose?.Value.AttachmentRestricted == true;
    public string? AttachmentText => Attachment == null ? null : $"{Attachment.FileName} ({Attachment.Content.Length / 1024.0:0} KB)";
    public bool HasAttachment => Attachment != null;

    partial void OnSelectedKindChanged(Option<LeaveKind>? value)
    {
        OnPropertyChanged(nameof(IsShort));
        OnPropertyChanged(nameof(IsFullDay));
        LoadTypes();
        Recompute();
    }

    partial void OnSelectedPurposeChanged(Option<LeavePurposeDto>? value)
    {
        OnPropertyChanged(nameof(ShowMarriageFor));
        OnPropertyChanged(nameof(AllowsAttachment));
        OnPropertyChanged(nameof(AttachmentRestricted));
        if (!AllowsAttachment) Attachment = null;
        if (!ShowMarriageFor) SelectedMarriageFor = null;
        SelectDefaultType();
        Recompute();
    }

    partial void OnAttachmentChanged(PickedAttachment? value)
    {
        OnPropertyChanged(nameof(AttachmentText));
        OnPropertyChanged(nameof(HasAttachment));
    }

    partial void OnShortDateChanged(DateTime value) => Recompute();
    partial void OnFromTimeChanged(TimeSpan value) => Recompute();
    partial void OnToTimeChanged(TimeSpan value) => Recompute();
    partial void OnDayCountTextChanged(string value) => Recompute();
    partial void OnFromDateChanged(DateTime value) => Recompute();
    partial void OnSelectedTypeChanged(Option<LeaveTypeDto>? value) => Recompute();

    public override async Task OnAppearingAsync()
    {
        if (_masters != null) { await LoadExistingAsync(); Recompute(); return; } // returning from camera / picker
        _loading = true;
        try
        {
            _masters = await _leave.GetMastersAsync();
            if (_masters == null && Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
            {
                try { await _leave.RefreshMastersAsync(CancellationToken.None); _masters = await _leave.GetMastersAsync(); }
                catch (Exception ex) { ErrorMessage = ex.Message; }
            }
            HasMasters = _masters != null;
            if (_masters == null) return;
            var cachedAt = await _leave.CachedAtAsync(LeaveService.MastersCacheName);
            MastersInfo = cachedAt is DateTime c ? LocalizationManager.F("Leave_MastersFrom", Local(c)) : null;
            var id = _masters.Identity;
            IdentityName = LeaveText.Name(id.FullName, id.FullNameHindi);
            IdentityCode = id.EmployeeCode;
            IdentityDepartment = id.Department;
            IdentityDesignation = id.Designation;
            IdentityManager = string.IsNullOrWhiteSpace(id.ReportingManagerName) ? null
                : $"{id.ReportingManagerName}{(string.IsNullOrWhiteSpace(id.ReportingManagerCode) ? "" : " (" + id.ReportingManagerCode + ")")}";
            _calendar = LeaveFormLogic.CalendarFor(_masters);

            var today = TodayLocal();
            ShortDate = today;
            FromDate = today;
            FromDateEditable = _masters.Settings.AllowChangeFromDate;
            MinimumDate = _masters.Settings.AllowBackdatedLeave || _masters.Settings.AllowBackdatedShortLeave
                ? today.AddDays(-Math.Max(0, _masters.Settings.LeaveMaxBackdatedDays)) : today;
            MaximumDate = today.AddDays(400);
            if (LeaveCalculator.TryParseTime(_masters.Settings.ShiftStartTime, out var shift))
            {
                FromTime = shift.ToTimeSpan();
                ToTime = shift.ToTimeSpan().Add(TimeSpan.FromHours(Math.Min(1, _masters.Settings.ShortLeaveMaximumHours)));
            }

            Kinds.Clear();
            Kinds.Add(new Option<LeaveKind>(LeaveKind.FullDay, LocalizationManager.T("LeaveKind_FullDay")));
            Kinds.Add(new Option<LeaveKind>(LeaveKind.Short, LocalizationManager.T("LeaveKind_Short")));
            Purposes.Clear();
            // The server already filters by eligibility (e.g. Maternity only when the employee is eligible).
            foreach (var p in _masters.Purposes.OrderBy(p => p.SortOrder))
                Purposes.Add(new Option<LeavePurposeDto>(p, LeaveText.Name(p.Name, p.NameHindi)));
            MarriageOptions.Clear();
            foreach (var m in new[] { MarriageFor.Self, MarriageFor.Brother, MarriageFor.Sister })
                MarriageOptions.Add(new Option<MarriageFor>(m, LocalizationManager.T("MarriageFor_" + m)));
            await LoadExistingAsync();
            SelectedKind = Kinds[0];
            SelectedPurpose = Purposes.FirstOrDefault();
        }
        finally
        {
            _loading = false;
            Recompute();
        }
    }

    private DateTime TodayLocal() => NowLocal().Date;

    private DateTime NowLocal() =>
        TimeZoneHelper.ToLocal(_session.TrustedUtcNow ?? DateTime.UtcNow, _settings.Current.GetString(SettingKeys.TimeZoneId));

    private async Task LoadExistingAsync()
    {
        var mine = await _leave.GetMineAsync();
        // Requests saved on this phone but not yet accepted count as pending (no double booking offline).
        _existing = mine.Where(l => l.LeaveRequestId != _requestId)
            .Select(l => LeaveFormLogic.ToExisting(l.LeaveRequestId, l.Kind, l.ServerStatus ?? LeaveStatus.PendingApproval,
                l.FromDateLocal, l.ToDateLocal, l.FromTimeLocal, l.ToTimeLocal))
            .ToList();
    }

    private void LoadTypes()
    {
        if (_masters == null) return;
        var kind = SelectedKind?.Value ?? LeaveKind.FullDay;
        Types.Clear();
        foreach (var t in LeaveFormLogic.TypesFor(kind, _masters.Types))
            Types.Add(new Option<LeaveTypeDto>(t, LeaveText.Name(t.Name, t.NameHindi)));
        SelectDefaultType();
    }

    private void SelectDefaultType()
    {
        if (_masters == null || Types.Count == 0) return;
        var id = LeaveFormLogic.DefaultLeaveType(SelectedPurpose?.Value, SelectedKind?.Value ?? LeaveKind.FullDay, Types.Select(t => t.Value).ToList());
        SelectedType = Types.FirstOrDefault(t => t.Value.LeaveTypeId == id) ?? Types[0];
    }

    private void Recompute()
    {
        if (_loading || _masters == null) return;
        var policy = SelectedType == null ? null : _masters.Policies.FirstOrDefault(p => p.LeaveTypeId == SelectedType.Value.LeaveTypeId);
        _rules = LeaveFormLogic.RulesFor(_masters.Settings, policy);
        var culture = LocalizationManager.Instance.Culture;
        if (IsShort)
        {
            _result = LeaveRules.ValidateShort(DateOnly.FromDateTime(ShortDate), TimeOnly.FromTimeSpan(FromTime), TimeOnly.FromTimeSpan(ToTime),
                NowLocal(), _rules, _existing, _calendar, _requestId);
            ComputedText = _result.DurationMinutes is int m && m > 0
                ? LocalizationManager.F("Leave_Duration", m / 60, m % 60) : null;
        }
        else
        {
            var days = int.TryParse(DayCountText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            _result = LeaveRules.ValidateFullDay(DateOnly.FromDateTime(FromDate), days, DateOnly.FromDateTime(TodayLocal()), _calendar, _rules, _existing, _requestId);
            ComputedText = days >= 1 && !_result.Has(LeaveErrorCodes.ToDateUnresolvable)
                ? LocalizationManager.F("Leave_ToComputed", _result.To.ToString("ddd, dd MMM yyyy", culture), _result.CalendarDays, _result.WorkingDays)
                : null;
        }
        ValidationText = _result.IsValid ? null : string.Join("\n", _result.Errors.Select(e => "• " + LeaveText.Error(e, _rules, _result)));
    }

    [RelayCommand]
    private Task TakePhotoAsync() => RunAsync(async () =>
    {
        var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.VisitDocument, "Leave_AttachmentCamera"));
        if (r != null) Attachment = new PickedAttachment($"leave_{DateTime.Now:yyyyMMdd_HHmm}.jpg", "image/jpeg", r.Jpeg);
    });

    [RelayCommand]
    private Task PickFileAsync() => RunAsync(async () =>
    {
        var types = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
        {
            [DevicePlatform.Android] = new[] { "application/pdf", "image/jpeg" }
        });
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = LocalizationManager.T("Leave_AttachmentPick"), FileTypes = types });
        if (file == null) return;
        var contentType = file.ContentType is { Length: > 0 } ct ? ct
            : file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "image/jpeg";
        if (contentType == "image/jpg") contentType = "image/jpeg";
        if (!LeaveFormLogic.AttachmentTypeAllowed(contentType)) { ErrorMessage = LocalizationManager.T("Leave_AttachmentType"); return; }
        await using var stream = await file.OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        if (ms.Length > LeaveFormLogic.MaxAttachmentBytes) { ErrorMessage = LocalizationManager.T("Leave_AttachmentTooLarge"); return; }
        var bytes = ms.ToArray();
        if (contentType == "application/pdf" && !SalarySlipMonths.LooksLikePdf(bytes)) { ErrorMessage = LocalizationManager.T("Leave_AttachmentType"); return; }
        Attachment = new PickedAttachment(Path.GetFileName(file.FileName), contentType, bytes);
    });

    [RelayCommand]
    private void RemoveAttachment() => Attachment = null;

    [RelayCommand]
    private Task SubmitAsync() => RunAsync(async () =>
    {
        if (_masters == null) { ErrorMessage = LocalizationManager.T("Leave_NoMasters"); return; }
        await LoadExistingAsync();
        Recompute();
        if (SelectedPurpose == null) { ErrorMessage = LocalizationManager.T("Leave_PurposeRequired"); return; }
        if (SelectedType == null) { ErrorMessage = LocalizationManager.T("Leave_TypeRequired"); return; }
        if (ShowMarriageFor && SelectedMarriageFor == null) { ErrorMessage = LocalizationManager.T("Leave_MarriageForRequired"); return; }
        if (_result == null || !_result.IsValid) { ErrorMessage = ValidationText ?? LocalizationManager.T("Leave_Invalid"); return; }
        if (_result.AttachmentRequired && AllowsAttachment && Attachment == null) { ErrorMessage = LocalizationManager.T("Leave_AttachmentRequired"); return; }
        if (string.IsNullOrWhiteSpace(Remarks)) { ErrorMessage = LocalizationManager.T("Leave_RemarksRequired"); return; }

        var kind = SelectedKind?.Value ?? LeaveKind.FullDay;
        var from = kind == LeaveKind.Short ? ShortDate.Date : FromDate.Date;
        var to = _result.To.ToDateTime(TimeOnly.MinValue);
        var request = new LeaveSubmitRequest
        {
            LeaveRequestId = _requestId, LeaveKind = kind, LeaveTypeId = SelectedType.Value.LeaveTypeId, PurposeId = SelectedPurpose.Value.PurposeId,
            MarriageFor = ShowMarriageFor ? SelectedMarriageFor?.Value : null, FromDateLocal = from,
            DayCount = kind == LeaveKind.FullDay ? int.Parse(DayCountText, CultureInfo.InvariantCulture) : null,
            ToDateLocal = to,
            FromTimeLocal = kind == LeaveKind.Short ? LeaveCalculator.FormatTime(TimeOnly.FromTimeSpan(FromTime)) : null,
            ToTimeLocal = kind == LeaveKind.Short ? LeaveCalculator.FormatTime(TimeOnly.FromTimeSpan(ToTime)) : null,
            Remarks = Remarks.Trim(), DeviceCreatedUtc = DateTime.UtcNow
        };
        var display = new LocalLeave
        {
            LeaveRequestId = _requestId, Kind = kind, LeaveTypeId = request.LeaveTypeId, LeaveTypeName = SelectedType.Name,
            PurposeId = request.PurposeId, PurposeName = SelectedPurpose.Name, MarriageFor = request.MarriageFor, FromDateLocal = from, ToDateLocal = to,
            FromTimeLocal = request.FromTimeLocal, ToTimeLocal = request.ToTimeLocal, DurationMinutes = _result.DurationMinutes,
            DayCount = _result.ChargeableDays, Remarks = request.Remarks, AttachmentRequired = _result.AttachmentRequired
        };
        await _leave.SubmitAsync(request, display, AllowsAttachment ? Attachment : null);
        _sync.Trigger("leave");
        await Dialogs.AlertAsync(LocalizationManager.T("Leave_Saved"));
        _requestId = Guid.NewGuid();
        Attachment = null;
        await Shell.Current.GoToAsync("..");
    }, showAlert: true);
}

// ====================================================================================================== my leave

public sealed record LeaveRow(LocalLeave L, LocalActionState State, string? Error, LeaveRequestDto? Server, bool PendingAction, bool CanWithdrawPermission)
{
    private static string D(DateTime d) => d.ToString("dd MMM yyyy", LocalizationManager.Instance.Culture);
    public string Title => $"{L.PurposeName} • {L.LeaveTypeName}";
    public string When => L.Kind == LeaveKind.Short
        ? $"{D(L.FromDateLocal)}  {L.FromTimeLocal}–{L.ToTimeLocal}"
        : L.FromDateLocal.Date == L.ToDateLocal.Date ? D(L.FromDateLocal) : $"{D(L.FromDateLocal)} – {D(L.ToDateLocal)}";
    public string Detail => L.Kind == LeaveKind.Short
        ? LocalizationManager.F("Leave_Duration", (L.DurationMinutes ?? 0) / 60, (L.DurationMinutes ?? 0) % 60)
        : LocalizationManager.F("Leave_Days", (L.DayCount ?? 0).ToString("0.#", CultureInfo.InvariantCulture));
    public string StatusText => State != LocalActionState.ServerConfirmed || L.ServerStatus == null
        ? LeaveText.State(State) : LocalizationManager.T("LeaveStatus_" + L.ServerStatus);
    public bool IsLocalOnly => State != LocalActionState.ServerConfirmed;
    public string? ErrorText => string.IsNullOrWhiteSpace(Error) ? null : LocalizationManager.F("Pending_LastError", Error);
    public string? ApprovedByText
    {
        get
        {
            var step = Server?.Approvals.Where(a => a.Decision is LeaveDecision.Approve or LeaveDecision.HrOverrideApprove).OrderByDescending(a => a.Level).FirstOrDefault();
            return step?.ApproverName is { Length: > 0 } n && L.ServerStatus == LeaveStatus.Approved ? LocalizationManager.F("Leave_ApprovedBy", n) : null;
        }
    }
    public string? DecisionRemarks
    {
        get
        {
            var step = Server?.Approvals.Where(a => a.Decision is LeaveDecision.Reject or LeaveDecision.HrOverrideReject or LeaveDecision.Clarify)
                .OrderByDescending(a => a.DecidedUtc).FirstOrDefault();
            if (step == null || string.IsNullOrWhiteSpace(step.Remarks)) return null;
            return LocalizationManager.F(step.Decision == LeaveDecision.Clarify ? "Leave_ClarificationAsked" : "Leave_RejectionReason", step.Remarks);
        }
    }
    public string? AttachmentWarning => L.AttachmentRequired && !L.HasLocalAttachment && (Server?.Attachments.Count ?? 0) == 0
        ? LocalizationManager.T("Leave_AttachmentRequiredWarning") : null;
    public bool CanWithdraw => !PendingAction && CanWithdrawPermission && Server?.CanWithdraw == true;
    public bool CanRespond => !PendingAction && Server?.CanRespond == true && L.ServerStatus == LeaveStatus.ClarificationRequired;
    public string? PendingActionText => PendingAction ? LocalizationManager.T("Leave_ActionPending") : null;
}

public sealed partial class MyLeaveViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.LeaveMine;

    private readonly LeaveService _leave;
    private readonly AccessService _access;
    private readonly SyncEngine _sync;

    public MyLeaveViewModel(LeaveService leave, AccessService access, SyncEngine sync)
    {
        _leave = leave;
        _access = access;
        _sync = sync;
    }

    public ObservableCollection<LeaveRow> Items { get; } = new();
    public ObservableCollection<string> Balances { get; } = new();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string? _balanceInfo;
    [ObservableProperty] private bool _canApply;

    public override async Task OnAppearingAsync()
    {
        CanApply = _access.Has(P.LeaveApply);
        await LoadAsync();
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await RefreshAsync();
    }

    private async Task LoadAsync()
    {
        var mine = await _leave.GetMineAsync();
        var outbox = await _leave.OutboxByLeaveAsync();
        var canWithdraw = _access.Has(P.LeaveWithdraw);
        Items.Clear();
        foreach (var l in mine)
        {
            var rows = outbox[l.LeaveRequestId].ToList();
            var create = rows.FirstOrDefault(r => r.Operation == EnterpriseOperations.LeaveCreate);
            var state = create == null || l.ServerStatus != null && OutboxStateMachine.IsServerConfirmed(create.Status)
                ? LocalActionState.ServerConfirmed
                : LeaveFormLogic.StateOf(OutboxStateMachine.IsServerConfirmed(create.Status), create.Attempts, create.PermanentError || create.Status == SyncStatus.UploadError);
            var pendingAction = rows.Any(r => r.Operation is EnterpriseOperations.LeaveWithdraw or EnterpriseOperations.LeaveRespond
                                              && !OutboxStateMachine.IsServerConfirmed(r.Status));
            var error = rows.Where(r => !OutboxStateMachine.IsServerConfirmed(r.Status)).Select(r => r.LastError).FirstOrDefault(e => !string.IsNullOrEmpty(e));
            Items.Add(new LeaveRow(l, state, error, LeaveService.ServerDto(l), pendingAction, canWithdraw));
        }
        IsEmpty = Items.Count == 0;

        Balances.Clear();
        var balance = await _leave.GetBalanceAsync();
        foreach (var b in balance?.Items ?? Array.Empty<LeaveBalanceDto>())
            Balances.Add($"{b.Name}: " + (b.Available is decimal a
                ? LocalizationManager.F("Leave_BalanceAvailable", a.ToString("0.#", CultureInfo.InvariantCulture))
                : LocalizationManager.T("Leave_BalanceNotMaintained")));
        BalanceInfo = balance == null ? LocalizationManager.T("Leave_BalanceUnknown") : null;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
            {
                await _leave.RefreshMineAsync(CancellationToken.None);
                await _leave.RefreshBalanceAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }

    [RelayCommand] private Task ApplyAsync() => AppFlow.PushAsync(Routes.LeaveApply);

    [RelayCommand]
    private Task WithdrawAsync(LeaveRow? row) => RunAsync(async () =>
    {
        if (row is not { CanWithdraw: true }) return;
        if (!await Dialogs.ConfirmAsync(LocalizationManager.T("Leave_WithdrawConfirm"))) return;
        var reason = await Dialogs.PromptAsync(LocalizationManager.T("Leave_WithdrawReason"), LocalizationManager.T("Leave_Withdraw"), maxLength: 500);
        if (reason == null) return;
        await _leave.WithdrawAsync(row.L.LeaveRequestId, reason);
        _sync.Trigger("leave-withdraw");
        await Dialogs.ToastAsync(LocalizationManager.T("Leave_ActionSaved"));
        await LoadAsync();
    }, showAlert: true);

    [RelayCommand]
    private Task RespondAsync(LeaveRow? row) => RunAsync(async () =>
    {
        if (row is not { CanRespond: true }) return;
        var reply = await Dialogs.PromptAsync(LocalizationManager.T("Leave_RespondPrompt"), LocalizationManager.T("Leave_Respond"), maxLength: 1000);
        if (string.IsNullOrWhiteSpace(reply)) { if (reply != null) ErrorMessage = LocalizationManager.T("Leave_RemarksRequired"); return; }
        await _leave.RespondAsync(row.L.LeaveRequestId, reply);
        _sync.Trigger("leave-respond");
        await Dialogs.ToastAsync(LocalizationManager.T("Leave_ActionSaved"));
        await LoadAsync();
    }, showAlert: true);
}

// ====================================================================================================== approvals

public sealed record ApprovalRow(LeaveRequestDto R, LeaveDecisionIntent? Intent)
{
    private static string D(DateTime d) => d.ToString("dd MMM yyyy", LocalizationManager.Instance.Culture);
    public string Employee => $"{R.EmployeeName} ({R.EmployeeCode})" + (string.IsNullOrWhiteSpace(R.Department) ? "" : " • " + R.Department);
    public string Title => $"{R.PurposeName} • {R.LeaveTypeName}";
    public string When => R.LeaveKind == LeaveKind.Short
        ? $"{D(R.FromDateLocal)}  {R.FromTimeLocal}–{R.ToTimeLocal}"
        : R.FromDateLocal.Date == R.ToDateLocal.Date ? D(R.FromDateLocal) : $"{D(R.FromDateLocal)} – {D(R.ToDateLocal)}";
    public string Detail => R.LeaveKind == LeaveKind.Short
        ? LocalizationManager.F("Leave_Duration", (R.DurationMinutes ?? 0) / 60, (R.DurationMinutes ?? 0) % 60)
        : LocalizationManager.F("Leave_Days", (R.WorkingDayCount ?? R.DayCount ?? 0).ToString("0.#", CultureInfo.InvariantCulture));
    public string Remarks => R.Remarks;
    public string? LevelText => R.RequiredLevels > 1 ? LocalizationManager.F("Leave_Level", R.CurrentLevel, R.RequiredLevels) : null;
    public bool CanDecide => Intent == null || Intent.State == LocalActionState.UploadError;
    public string? IntentText => Intent == null ? null
        : Intent.State == LocalActionState.ServerConfirmed
            ? LocalizationManager.F("Leave_IntentConfirmed", LocalizationManager.T("LeaveDecision_" + Intent.Decision))
            : Intent.State == LocalActionState.UploadError
                ? LocalizationManager.F("Leave_IntentFailed", LocalizationManager.T("LeaveDecision_" + Intent.Decision), Intent.Error)
                : LocalizationManager.F("Leave_IntentPending", LocalizationManager.T("LeaveDecision_" + Intent.Decision));
}

public sealed partial class LeaveApprovalsViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.LeaveApprovals;

    private readonly LeaveService _leave;
    private readonly SyncEngine _sync;

    public LeaveApprovalsViewModel(LeaveService leave, SyncEngine sync)
    {
        _leave = leave;
        _sync = sync;
    }

    public ObservableCollection<ApprovalRow> Items { get; } = new();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string? _cacheInfo;

    public override async Task OnAppearingAsync()
    {
        await LoadAsync();
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await RefreshAsync();
    }

    private async Task LoadAsync()
    {
        var list = await _leave.GetApprovalsAsync();
        var intents = await _leave.DecisionIntentsAsync();
        Items.Clear();
        foreach (var r in list.OrderBy(r => r.FromDateLocal)) Items.Add(new ApprovalRow(r, intents.GetValueOrDefault(r.LeaveRequestId)));
        IsEmpty = Items.Count == 0;
        var at = await _leave.CachedAtAsync(LeaveService.ApprovalsCacheName);
        CacheInfo = at is DateTime t ? LocalizationManager.F("Leave_ListFrom", Local(t)) : null;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await _leave.RefreshApprovalsAsync(CancellationToken.None);
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }

    [RelayCommand] private Task ApproveAsync(ApprovalRow? row) => DecideAsync(row, LeaveDecision.Approve);
    [RelayCommand] private Task RejectAsync(ApprovalRow? row) => DecideAsync(row, LeaveDecision.Reject);
    [RelayCommand] private Task ClarifyAsync(ApprovalRow? row) => DecideAsync(row, LeaveDecision.Clarify);

    private Task DecideAsync(ApprovalRow? row, LeaveDecision decision) => RunAsync(async () =>
    {
        if (row is not { CanDecide: true }) return;
        var remarks = "";
        if (LeaveFormLogic.RemarksRequired(decision))
        {
            var r = await Dialogs.PromptAsync(LocalizationManager.T(decision == LeaveDecision.Reject ? "Leave_RejectReason" : "Leave_ClarifyRemarks"),
                LocalizationManager.T("LeaveDecision_" + decision), maxLength: 1000);
            if (r == null) return;
            if (string.IsNullOrWhiteSpace(r)) { ErrorMessage = LocalizationManager.T("Leave_RemarksRequired"); return; }
            remarks = r;
        }
        else
        {
            if (!await Dialogs.ConfirmAsync(LocalizationManager.F("Leave_ApproveConfirm", row.R.EmployeeName))) return;
            remarks = await Dialogs.PromptAsync(LocalizationManager.T("Leave_ApproveRemarks"), LocalizationManager.T("LeaveDecision_Approve"), maxLength: 1000) ?? "";
        }
        await _leave.DecideAsync(row.R, decision, remarks);
        _sync.Trigger("leave-decision");
        await Dialogs.AlertAsync(Connectivity.Current.NetworkAccess == NetworkAccess.Internet
            ? LocalizationManager.T("Leave_DecisionQueuedOnline") : LocalizationManager.T("Leave_DecisionQueuedOffline"));
        await LoadAsync();
    }, showAlert: true);
}
