using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Maui.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Business;

namespace Orient.Mobile.ViewModels;

public sealed record AssignmentItem(VisitAssignmentDto Dto)
{
    public string Title => Dto.PartyName;
    public string Subtitle => $"{Dto.VisitType} • {LocalizationManager.F("Visit_Planned", Dto.PlannedDateLocal.ToString("dd MMM", LocalizationManager.Instance.Culture) + (string.IsNullOrEmpty(Dto.PlannedTimeLocal) ? "" : " " + Dto.PlannedTimeLocal))}";
    public string PriorityText => LocalizationManager.F("Visit_Priority", LocalizationManager.T("Priority_" + Dto.Priority));
    public string StatusText => LocalizationManager.T("VisitStatus_" + Dto.Status);
    public bool CanStart => Dto.Status == VisitStatus.Pending && Dto.VisitId == null;
    public bool HasVisit => Dto.VisitId != null;
}

public sealed partial class VisitsViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.Visits;

    private readonly LocalDatabase _db;
    private readonly DataRefreshService _refresh;

    public VisitsViewModel(LocalDatabase db, DataRefreshService refresh)
    {
        _db = db;
        _refresh = refresh;
    }

    public ObservableCollection<LocalVisit> MyVisits { get; } = new();
    public ObservableCollection<AssignmentItem> Assigned { get; } = new();

    [ObservableProperty] private bool _showAssigned;
    [ObservableProperty] private bool _isRefreshing;

    public override Task OnAppearingAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        var conn = await _db.GetAsync();
        var visits = await conn.Table<LocalVisit>().OrderByDescending(v => v.CreatedUtc).Take(200).ToListAsync();
        MyVisits.Clear();
        foreach (var v in visits) MyVisits.Add(v);
        Assigned.Clear();
        foreach (var a in await _refresh.GetAssignmentsAsync()) Assigned.Add(new AssignmentItem(a));
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
            {
                await _refresh.RefreshAssignmentsAsync(CancellationToken.None);
                await _refresh.RefreshHistoryAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }

    [RelayCommand] private void ShowMine() => ShowAssigned = false;
    [RelayCommand] private void ShowAssignedTab() => ShowAssigned = true;

    [RelayCommand]
    private Task OpenAsync(LocalVisit? visit) => visit == null ? Task.CompletedTask
        : AppFlow.PushAsync(Routes.VisitDetail, new Dictionary<string, object> { ["visitId"] = visit.VisitId.ToString() });

    [RelayCommand]
    private Task StartAssignedAsync(AssignmentItem? item)
    {
        if (item == null) return Task.CompletedTask;
        if (item.Dto.VisitId is Guid vid)
            return AppFlow.PushAsync(Routes.VisitDetail, new Dictionary<string, object> { ["visitId"] = vid.ToString() });
        return AppFlow.PushAsync(Routes.NewVisit, new Dictionary<string, object> { ["assignmentId"] = item.Dto.AssignmentId.ToString() });
    }

    [RelayCommand]
    private Task NewAsync() => AppFlow.PushAsync(Routes.NewVisit);
}

public sealed partial class NewVisitViewModel : BaseViewModel, IQueryAttributable
{
    public override string? MenuKey => MenuKeys.NewVisit;

    private readonly DataRefreshService _refresh;
    private readonly VisitService _visits;
    private Guid? _assignmentId;
    private bool _loaded;

    public NewVisitViewModel(DataRefreshService refresh, VisitService visits, FieldContextService field)
    {
        _refresh = refresh;
        _visits = visits;
        Location = new LocationPanel(field);
    }

    public LocationPanel Location { get; }
    public ObservableCollection<Option<MasterItemDto>> VisitTypes { get; } = new();
    public ObservableCollection<Option<MasterItemDto>> Purposes { get; } = new();

    [ObservableProperty] private Option<MasterItemDto>? _selectedType;
    [ObservableProperty] private Option<MasterItemDto>? _selectedPurpose;
    [ObservableProperty] private string _partyName = "";
    [ObservableProperty] private string? _contactPerson;
    [ObservableProperty] private string? _contactPhone;
    [ObservableProperty] private string? _purposeText;
    [ObservableProperty] private string? _plannedLocationText;
    [ObservableProperty] private string? _remarks;
    [ObservableProperty] private bool _useCurrentLocation;
    [ObservableProperty] private bool _hasMasters = true;
    [ObservableProperty] private string? _instructions;
    private double? _plannedLat, _plannedLon;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("assignmentId", out var a) && Guid.TryParse(a?.ToString(), out var id)) _assignmentId = id;
    }

    partial void OnUseCurrentLocationChanged(bool value)
    {
        if (value) _ = Location.AcquireAsync();
    }

    public override async Task OnAppearingAsync()
    {
        if (_loaded) return;
        _loaded = true;
        var masters = await _refresh.GetVisitMastersAsync();
        var hi = LocalizationManager.Instance.CurrentLanguage == "hi";
        foreach (var t in masters.VisitTypes) VisitTypes.Add(new Option<MasterItemDto>(t, hi && !string.IsNullOrEmpty(t.NameHindi) ? t.NameHindi! : t.Name));
        foreach (var p in masters.Purposes) Purposes.Add(new Option<MasterItemDto>(p, hi && !string.IsNullOrEmpty(p.NameHindi) ? p.NameHindi! : p.Name));
        HasMasters = VisitTypes.Count > 0;
        if (_assignmentId is Guid aid)
        {
            var a = (await _refresh.GetAssignmentsAsync()).FirstOrDefault(x => x.AssignmentId == aid);
            if (a != null)
            {
                SelectedType = VisitTypes.FirstOrDefault(t => t.Value.Id == a.VisitTypeId);
                PartyName = a.PartyName;
                ContactPerson = a.ContactPerson;
                ContactPhone = a.ContactPhone;
                PurposeText = a.Purpose;
                PlannedLocationText = a.LocationText;
                _plannedLat = a.Latitude;
                _plannedLon = a.Longitude;
                Instructions = string.Join("\n", new[] { a.Instructions, a.ExpectedOutcome }.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
        }
    }

    [RelayCommand]
    private Task CreateAsync() => RunAsync(async () =>
    {
        if (SelectedType == null)
        {
            ErrorMessage = HasMasters ? LocalizationManager.T("Visit_SelectType") : LocalizationManager.T("Visit_NoMasters");
            return;
        }
        if (string.IsNullOrWhiteSpace(PartyName)) { ErrorMessage = LocalizationManager.T("Visit_EnterParty"); return; }
        double? lat = _plannedLat, lon = _plannedLon;
        if (UseCurrentLocation && Location.Context?.Fix is { } fix) { lat = fix.Latitude; lon = fix.Longitude; }
        var id = await _visits.CreateAsync(new VisitDraft(_assignmentId, SelectedType.Value.Id, SelectedType.Name, SelectedPurpose?.Value.Id,
            PartyName, ContactPerson, ContactPhone, PurposeText, PlannedLocationText, lat, lon, Remarks));
        await Dialogs.ToastAsync(LocalizationManager.T("Visit_Created"));
        await Shell.Current.GoToAsync($"../{Routes.VisitDetail}", new Dictionary<string, object> { ["visitId"] = id.ToString() });
    }, showAlert: true);
}

public sealed partial class ChecklistEntry : ObservableObject
{
    public ChecklistEntry(string item) => Item = item;
    public string Item { get; }
    [ObservableProperty] private bool _done;
    [ObservableProperty] private string? _remark;
}

public sealed partial class VisitDetailViewModel : BaseViewModel, IQueryAttributable
{
    public override string? MenuKey => MenuKeys.Visits;

    private readonly VisitService _visits;
    private readonly SettingsService _settings;
    private readonly CaptureService _capture;
    private readonly IPlatformPermissions _permissions;
    private Guid _visitId;
    private CancellationTokenSource? _speechCts;

    public VisitDetailViewModel(VisitService visits, SettingsService settings, CaptureService capture, IPlatformPermissions permissions, FieldContextService field)
    {
        _visits = visits;
        _settings = settings;
        _capture = capture;
        _permissions = permissions;
        Location = new LocationPanel(field);
        foreach (var o in Enum.GetValues<VisitOutcome>()) Outcomes.Add(new Option<VisitOutcome>(o, LocalizationManager.T("Outcome_" + o)));
    }

    public LocationPanel Location { get; }
    public ObservableCollection<ChecklistEntry> Checklist { get; } = new();
    public ObservableCollection<CaptureResult> Photos { get; } = new();
    public ObservableCollection<Option<VisitOutcome>> Outcomes { get; } = new();

    [ObservableProperty] private LocalVisit? _visit;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private string? _timesText;
    [ObservableProperty] private bool _canCheckIn;
    [ObservableProperty] private bool _canWork;
    [ObservableProperty] private bool _readOnly;
    // Activity
    [ObservableProperty] private string? _notes;
    [ObservableProperty] private string? _workDetails;
    [ObservableProperty] private string? _contactDetails;
    [ObservableProperty] private bool _isListening;
    // Check-out
    [ObservableProperty] private Option<VisitOutcome>? _selectedOutcome;
    [ObservableProperty] private string? _workCompleted;
    [ObservableProperty] private bool _followUpRequired;
    [ObservableProperty] private DateTime _followUpDate = DateTime.Today.AddDays(1);
    [ObservableProperty] private string? _nextAction;
    [ObservableProperty] private string? _checkOutRemarks;
    [ObservableProperty] private CaptureResult? _checkOutPhoto;

    public byte[]? CheckOutPhotoPreview => CheckOutPhoto?.Jpeg;
    partial void OnCheckOutPhotoChanged(CaptureResult? value) => OnPropertyChanged(nameof(CheckOutPhotoPreview));

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("visitId", out var v) && Guid.TryParse(v?.ToString(), out var id)) _visitId = id;
    }

    public override async Task OnAppearingAsync()
    {
        await ReloadAsync();
        if (Location.Context == null && (CanCheckIn || CanWork)) _ = Location.AcquireAsync();
    }

    private async Task ReloadAsync()
    {
        Visit = await _visits.GetAsync(_visitId);
        if (Visit == null) return;
        StatusText = $"{LocalizationManager.T("VisitStatus_" + Visit.Status)} • {LocalizationManager.T("Status_" + Visit.SyncStatus)}";
        var parts = new List<string>();
        if (Visit.CheckInUtc is DateTime ci) parts.Add(LocalizationManager.F("Visit_CheckInAt", Local(ci, "dd MMM HH:mm")));
        if (Visit.CheckOutUtc is DateTime co) parts.Add(LocalizationManager.F("Visit_CheckOutAt", Local(co, "dd MMM HH:mm")));
        if (Visit.ActivityCount > 0) parts.Add(LocalizationManager.F("Visit_ActivityCount", Visit.ActivityCount));
        TimesText = string.Join(" • ", parts);
        ReadOnly = Visit.FromServer || Visit.Status is VisitStatus.Completed or VisitStatus.Cancelled;
        CanCheckIn = !ReadOnly && Visit.Status == VisitStatus.Pending;
        CanWork = !ReadOnly && Visit.Status == VisitStatus.InProgress;
    }

    [RelayCommand]
    private Task RefreshLocationAsync() => Location.AcquireAsync();

    [RelayCommand]
    private Task CheckInAsync() => RunAsync(async () =>
    {
        if (!await _permissions.RequestForegroundLocationAsync()) { ErrorMessage = LocalizationManager.T("Perm_LocationDenied"); return; }
        var ctx = await Location.EnsureFreshAsync(TimeSpan.FromMinutes(2));
        if (ctx == null) return;
        if (ctx.Blocked) { await Dialogs.AlertAsync(ctx.BlockMessage!); return; }
        var s = await _settings.GetAsync();
        CaptureResult? selfie = null;
        if (s.GetBool(SettingKeys.RequireVisitSelfie))
        {
            selfie = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Selfie, EvidenceKind.VisitCheckInSelfie, "Visit_CheckIn",
                "Camera_LookAtCamera", s.GetBool(SettingKeys.EnableLivenessCheck)));
            if (selfie == null) { ErrorMessage = LocalizationManager.T("Visit_SelfieRequired"); return; }
        }
        await _visits.CheckInAsync(_visitId, ctx, selfie, null);
        await Dialogs.ToastAsync(LocalizationManager.T("Visit_CheckedIn"));
        await ReloadAsync();
    }, showAlert: true);

    [RelayCommand]
    private async Task AddChecklistItemAsync()
    {
        var text = await Dialogs.PromptAsync(LocalizationManager.T("Visit_ChecklistPrompt"), LocalizationManager.T("Visit_Checklist"));
        if (!string.IsNullOrWhiteSpace(text)) Checklist.Add(new ChecklistEntry(text.Trim()));
    }

    [RelayCommand]
    private void RemoveChecklistItem(ChecklistEntry? e)
    {
        if (e != null) Checklist.Remove(e);
    }

    [RelayCommand]
    private async Task AddPhotoAsync()
    {
        var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.VisitSupportingPhoto, "Visit_AddPhoto"));
        if (r != null) Photos.Add(r);
    }

    [RelayCommand]
    private void RemovePhoto(CaptureResult? p)
    {
        if (p != null) Photos.Remove(p);
    }

    /// <summary>Speech-to-text dictation into Notes (CommunityToolkit SpeechToText; uses the selected language).</summary>
    [RelayCommand]
    private async Task DictateAsync()
    {
        if (IsListening)
        {
            _speechCts?.Cancel();
            return;
        }
        if (!await _permissions.RequestMicrophoneAsync()) return;
        var stt = SpeechToText.Default;
        _speechCts = new CancellationTokenSource();
        try
        {
            if (!await stt.RequestPermissions(_speechCts.Token)) { await Dialogs.AlertAsync(LocalizationManager.T("Visit_SpeechUnavailable")); return; }
            IsListening = true;
            var tcs = new TaskCompletionSource<string?>();
            void Completed(object? s, SpeechToTextRecognitionResultCompletedEventArgs e) =>
                tcs.TrySetResult(e.RecognitionResult.IsSuccessful ? e.RecognitionResult.Text : null);
            stt.RecognitionResultCompleted += Completed;
            try
            {
                var culture = LocalizationManager.Instance.CurrentLanguage == "hi" ? new CultureInfo("hi-IN") : new CultureInfo("en-IN");
                await stt.StartListenAsync(new SpeechToTextOptions { Culture = culture, ShouldReportPartialResults = false }, _speechCts.Token);
                using var reg = _speechCts.Token.Register(() => tcs.TrySetResult(null));
                var text = await tcs.Task;
                await stt.StopListenAsync(CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(text)) Notes = string.IsNullOrWhiteSpace(Notes) ? text : Notes + " " + text;
            }
            finally
            {
                stt.RecognitionResultCompleted -= Completed;
            }
        }
        catch (Exception)
        {
            await Dialogs.AlertAsync(LocalizationManager.T("Visit_SpeechUnavailable"));
        }
        finally
        {
            IsListening = false;
        }
    }

    [RelayCommand]
    private Task SaveActivityAsync() => RunAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(Notes) && string.IsNullOrWhiteSpace(WorkDetails) && Checklist.Count == 0 && Photos.Count == 0)
        {
            ErrorMessage = LocalizationManager.T("Common_Required");
            return;
        }
        var checklist = Checklist.Select(c => new ChecklistItemDto { Item = c.Item, Done = c.Done, Remark = c.Remark }).ToList();
        await _visits.AddActivityAsync(_visitId, Notes, WorkDetails, ContactDetails, checklist, Photos.ToList());
        Notes = WorkDetails = ContactDetails = null;
        Checklist.Clear();
        Photos.Clear();
        await Dialogs.ToastAsync(LocalizationManager.T("Visit_ActivitySaved"));
        await ReloadAsync();
    }, showAlert: true);

    [RelayCommand]
    private async Task TakeCheckOutPhotoAsync()
    {
        var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.VisitCheckOutPhoto, "Visit_CheckOutPhoto"));
        if (r != null) CheckOutPhoto = r;
    }

    [RelayCommand]
    private Task CheckOutAsync() => RunAsync(async () =>
    {
        if (SelectedOutcome == null) { ErrorMessage = LocalizationManager.T("Visit_Outcome") + ": " + LocalizationManager.T("Common_Required"); return; }
        var ctx = await Location.EnsureFreshAsync(TimeSpan.FromMinutes(2));
        if (ctx == null) return;
        if (ctx.Blocked) { await Dialogs.AlertAsync(ctx.BlockMessage!); return; }
        DateTime? followUtc = FollowUpRequired ? DateTime.SpecifyKind(FollowUpDate.Date, DateTimeKind.Local).ToUniversalTime() : null;
        await _visits.CheckOutAsync(_visitId, ctx, SelectedOutcome.Value, WorkCompleted, FollowUpRequired, followUtc, NextAction, CheckOutRemarks, CheckOutPhoto);
        await Dialogs.AlertAsync(LocalizationManager.T("Visit_CheckedOut"));
        await Shell.Current.GoToAsync("..");
    }, showAlert: true);
}
