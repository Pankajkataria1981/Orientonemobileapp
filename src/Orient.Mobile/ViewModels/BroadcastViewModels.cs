using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Api;
using Orient.Mobile.Services.Enterprise;
using Orient.Mobile.Services.Sync;
using P = Orient.Domain.Permissions;

namespace Orient.Mobile.ViewModels;

// ====================================================================================================== inbox

public sealed partial class InboxRow : ObservableObject
{
    public InboxRow(LocalBroadcast b) => B = b;
    public LocalBroadcast B { get; private set; }
    [ObservableProperty] private bool _expanded;

    public string Title => B.Title;
    public string Body => B.Body;
    public string Meta => string.Join(" • ", new[]
    {
        B.SenderName,
        LocalizationManager.Instance.CurrentLanguage == "hi" && !string.IsNullOrWhiteSpace(B.CategoryNameHi) ? B.CategoryNameHi : B.CategoryName,
        DateTime.SpecifyKind(B.SentUtc, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM yyyy HH:mm", LocalizationManager.Instance.Culture)
    }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string PriorityText => LocalizationManager.T("Priority_" + B.Priority);
    public bool IsEmergency => B.Priority == BroadcastPriority.Emergency;
    public bool IsImportant => B.Priority == BroadcastPriority.Important;
    public bool IsUnread => B.ReadUtc == null;
    public bool NeedsAck => B.RequireAck && B.AckUtc == null;
    public string StateText => B.AckUtc is DateTime a ? LocalizationManager.F("Inbox_AcknowledgedAt", Local(a))
        : B.RequireAck ? LocalizationManager.T("Inbox_AckRequired")
        : B.ReadUtc != null ? LocalizationManager.T("Inbox_Read") : LocalizationManager.T("Inbox_Unread");
    public bool HasAttachment => B.HasAttachment;
    public bool Expired => B.ExpiresUtc is DateTime e && DateTime.SpecifyKind(e, DateTimeKind.Utc) < DateTime.UtcNow;

    private static string Local(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture);

    public void Update(LocalBroadcast b)
    {
        B = b;
        foreach (var p in new[] { nameof(IsUnread), nameof(NeedsAck), nameof(StateText) }) OnPropertyChanged(p);
    }
}

/// <summary>Inbox: cached offline, search + filters, mark read when opened, acknowledge (queued offline), attachment.</summary>
public sealed partial class InboxViewModel : BaseViewModel, IQueryAttributable
{
    public override string? MenuKey => MenuKeys.Inbox;

    private readonly BroadcastService _broadcasts;
    private readonly SyncEngine _sync;
    private List<LocalBroadcast> _all = new();
    private Guid? _openOnLoad;

    public InboxViewModel(BroadcastService broadcasts, SyncEngine sync)
    {
        _broadcasts = broadcasts;
        _sync = sync;
    }

    public ObservableCollection<InboxRow> Items { get; } = new();
    public ObservableCollection<Option<BroadcastPriority?>> PriorityFilters { get; } = new();
    public ObservableCollection<Option<string?>> CategoryFilters { get; } = new();
    [ObservableProperty] private string? _search;
    [ObservableProperty] private Option<BroadcastPriority?>? _selectedPriority;
    [ObservableProperty] private Option<string?>? _selectedCategory;
    [ObservableProperty] private bool _unreadOnly;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string? _emergencyText;

    partial void OnSearchChanged(string? value) => Apply();
    partial void OnSelectedPriorityChanged(Option<BroadcastPriority?>? value) => Apply();
    partial void OnSelectedCategoryChanged(Option<string?>? value) => Apply();
    partial void OnUnreadOnlyChanged(bool value) => Apply();

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("open", out var o) && Guid.TryParse(o?.ToString(), out var id)) _openOnLoad = id;
    }

    public override async Task OnAppearingAsync()
    {
        if (PriorityFilters.Count == 0)
        {
            PriorityFilters.Add(new Option<BroadcastPriority?>(null, LocalizationManager.T("Inbox_AllPriorities")));
            foreach (var p in new[] { BroadcastPriority.Emergency, BroadcastPriority.Important, BroadcastPriority.Normal })
                PriorityFilters.Add(new Option<BroadcastPriority?>(p, LocalizationManager.T("Priority_" + p)));
            SelectedPriority = PriorityFilters[0];
        }
        await LoadAsync();
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await RefreshAsync();
        if (_openOnLoad is Guid id)
        {
            _openOnLoad = null;
            if (Items.FirstOrDefault(i => i.B.BroadcastId == id) is { } row) await OpenAsync(row);
        }
    }

    private async Task LoadAsync()
    {
        _all = await _broadcasts.GetInboxAsync();
        var categories = _all.GroupBy(b => b.CategoryCode).Select(g => g.First()).OrderBy(b => b.CategoryName).ToList();
        var selectedCode = SelectedCategory?.Value;
        CategoryFilters.Clear();
        CategoryFilters.Add(new Option<string?>(null, LocalizationManager.T("Inbox_AllCategories")));
        foreach (var c in categories)
            CategoryFilters.Add(new Option<string?>(c.CategoryCode,
                LocalizationManager.Instance.CurrentLanguage == "hi" && !string.IsNullOrWhiteSpace(c.CategoryNameHi) ? c.CategoryNameHi! : c.CategoryName));
        SelectedCategory = CategoryFilters.FirstOrDefault(c => c.Value == selectedCode) ?? CategoryFilters[0];
        Apply();
        var attention = _all.FirstOrDefault(b => InboxFilter.NeedsAttention(BroadcastService.ToMessage(b)));
        EmergencyText = attention == null ? null : LocalizationManager.F("Home_EmergencyMessage", attention.Title);
    }

    private void Apply()
    {
        var q = new InboxQuery(Search, SelectedPriority?.Value, SelectedCategory?.Value, UnreadOnly);
        var ids = InboxFilter.Apply(_all.Select(BroadcastService.ToMessage), q, DateTime.UtcNow).Select(m => m.BroadcastId).ToList();
        var byId = _all.ToDictionary(b => b.BroadcastId);
        Items.Clear();
        foreach (var id in ids) Items.Add(new InboxRow(byId[id]));
        IsEmpty = Items.Count == 0;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try { await _broadcasts.PollInboxAsync(CancellationToken.None); }
        catch (Exception ex) { ErrorMessage = ex is ApiException a && a.IsTransient ? LocalizationManager.T("Err_Network") : ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }

    /// <summary>Opening a message shows the full text and marks it read (receipt queued in the outbox).</summary>
    [RelayCommand]
    private async Task OpenAsync(InboxRow? row)
    {
        if (row == null) return;
        row.Expanded = !row.Expanded;
        if (row.B.ReadUtc == null)
        {
            await _broadcasts.MarkReadAsync(row.B.BroadcastId);
            if (await _broadcasts.FindAsync(row.B.BroadcastId) is { } b) row.Update(b);
            _sync.Trigger("inbox-read");
        }
    }

    [RelayCommand]
    private Task AcknowledgeAsync(InboxRow? row) => RunAsync(async () =>
    {
        if (row is not { NeedsAck: true }) return;
        await _broadcasts.AcknowledgeAsync(row.B.BroadcastId);
        if (await _broadcasts.FindAsync(row.B.BroadcastId) is { } b) row.Update(b);
        _sync.Trigger("inbox-ack");
        await Dialogs.ToastAsync(Connectivity.Current.NetworkAccess == NetworkAccess.Internet
            ? LocalizationManager.T("Inbox_AckSaved") : LocalizationManager.T("Inbox_AckQueued"));
        await LoadAsync();
    }, showAlert: true);

    [RelayCommand]
    private Task AttachmentAsync(InboxRow? row) => RunAsync(async () =>
    {
        if (row is not { HasAttachment: true }) return;
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) { ErrorMessage = LocalizationManager.T("Inbox_AttachmentOffline"); return; }
        if (!await _broadcasts.OpenAttachmentAsync(row.B, CancellationToken.None)) await Dialogs.AlertAsync(LocalizationManager.T("Salary_NoViewer"));
    }, showAlert: true);
}

// ====================================================================================================== create

public sealed partial class TargetOption : ObservableObject
{
    public TargetOption(string kind, int id, string name) { Kind = kind; Id = id; Name = name; }
    public string Kind { get; }
    public int Id { get; }
    public string Name { get; }
    [ObservableProperty] private bool _selected;
}

/// <summary>New broadcast (broadcast.create.team/dept/all): targets limited to what broadcasts/meta allows; idempotent BroadcastId.</summary>
public sealed partial class BroadcastCreateViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.BroadcastCreate;

    private readonly BroadcastService _broadcasts;
    private readonly AccessService _access;
    private readonly SettingsService _settings;
    private readonly SyncEngine _sync;
    private BroadcastMetaResponse? _meta;
    private Guid _broadcastId = Guid.NewGuid();

    public BroadcastCreateViewModel(BroadcastService broadcasts, AccessService access, SettingsService settings, SyncEngine sync)
    {
        _broadcasts = broadcasts;
        _access = access;
        _settings = settings;
        _sync = sync;
    }

    public ObservableCollection<Option<BroadcastCategoryDto>> Categories { get; } = new();
    public ObservableCollection<Option<BroadcastPriority>> Priorities { get; } = new();
    public ObservableCollection<Option<string>> TargetKinds { get; } = new();
    public ObservableCollection<TargetOption> TargetItems { get; } = new();

    [ObservableProperty] private bool _hasMeta;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _body = "";
    [ObservableProperty] private Option<BroadcastCategoryDto>? _selectedCategory;
    [ObservableProperty] private Option<BroadcastPriority>? _selectedPriority;
    [ObservableProperty] private Option<string>? _selectedTargetKind;
    [ObservableProperty] private bool _requireAck;
    [ObservableProperty] private bool _canSchedule;
    [ObservableProperty] private bool _schedule;
    [ObservableProperty] private DateTime _scheduleDate = DateTime.Today;
    [ObservableProperty] private TimeSpan _scheduleTime = DateTime.Now.TimeOfDay.Add(TimeSpan.FromHours(1));
    [ObservableProperty] private bool _setExpiry;
    [ObservableProperty] private DateTime _expiryDate = DateTime.Today.AddDays(7);
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private int _maxTitle = 200;
    [ObservableProperty] private int _maxBody = 4000;
    [ObservableProperty] private string? _targetFilter;

    public bool TargetNeedsItems => SelectedTargetKind != null && SelectedTargetKind.Value != BroadcastTargetKinds.All;
    public DateTime Today => DateTime.Today;

    partial void OnSelectedTargetKindChanged(Option<string>? value)
    {
        OnPropertyChanged(nameof(TargetNeedsItems));
        LoadTargetItems();
    }

    partial void OnTargetFilterChanged(string? value) => LoadTargetItems();

    partial void OnSelectedCategoryChanged(Option<BroadcastCategoryDto>? value)
    {
        if (value == null) return;
        SelectedPriority = Priorities.FirstOrDefault(p => p.Value == (value.Value.IsEmergency ? BroadcastPriority.Emergency : value.Value.DefaultPriority)) ?? SelectedPriority;
        if (value.Value.IsEmergency) RequireAck = true;
    }

    public override async Task OnAppearingAsync()
    {
        if (_meta != null) return;
        await RunAsync(async () =>
        {
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) { ErrorMessage = LocalizationManager.T("Broadcast_OnlineOnly"); return; }
            _meta = await _broadcasts.GetMetaAsync(CancellationToken.None);
            HasMeta = _meta != null;
            if (_meta == null) return;
            var hi = LocalizationManager.Instance.CurrentLanguage == "hi";
            Categories.Clear();
            foreach (var c in _meta.Categories) Categories.Add(new Option<BroadcastCategoryDto>(c, hi && !string.IsNullOrWhiteSpace(c.NameHi) ? c.NameHi! : c.NameEn));
            Priorities.Clear();
            foreach (var p in new[] { BroadcastPriority.Normal, BroadcastPriority.Important, BroadcastPriority.Emergency })
                Priorities.Add(new Option<BroadcastPriority>(p, LocalizationManager.T("Priority_" + p)));
            TargetKinds.Clear();
            foreach (var k in _meta.AllowedTargetKinds.Where(k => BroadcastTargetKinds.Every.Contains(k)))
                TargetKinds.Add(new Option<string>(k, LocalizationManager.T("Target_" + k)));
            MaxTitle = _meta.MaxTitleLength > 0 ? _meta.MaxTitleLength : 200;
            MaxBody = _meta.MaxBodyLength > 0 ? _meta.MaxBodyLength : 4000;
            CanSchedule = _meta.CanSchedule && _access.Has(P.BroadcastSchedule) && _settings.Current.GetBool(SettingKeys.BroadcastAllowScheduling);
            RequireAck = _meta.DefaultRequireAck || _settings.Current.GetBool(SettingKeys.BroadcastAcknowledgmentRequired);
            SelectedPriority = Priorities.FirstOrDefault(p => p.Value == _meta.DefaultPriority) ?? Priorities[0];
            SelectedCategory = Categories.FirstOrDefault();
            SelectedTargetKind = TargetKinds.FirstOrDefault();
        });
    }

    private void LoadTargetItems()
    {
        TargetItems.Clear();
        if (_meta == null || SelectedTargetKind == null) return;
        var hi = LocalizationManager.Instance.CurrentLanguage == "hi";
        IEnumerable<SelectableItemDto> source = SelectedTargetKind.Value switch
        {
            BroadcastTargetKinds.Departments => _meta.Departments,
            BroadcastTargetKinds.Units => _meta.Units,
            BroadcastTargetKinds.Roles => _meta.Roles,
            BroadcastTargetKinds.Groups => _meta.Groups,
            BroadcastTargetKinds.Employees => _meta.Employees,
            _ => Array.Empty<SelectableItemDto>()
        };
        var f = TargetFilter?.Trim();
        foreach (var i in source)
        {
            var name = (hi && !string.IsNullOrWhiteSpace(i.NameHi) ? i.NameHi! : i.Name) + (string.IsNullOrWhiteSpace(i.Code) ? "" : $" ({i.Code})");
            if (!string.IsNullOrEmpty(f) && !name.Contains(f, StringComparison.CurrentCultureIgnoreCase)) continue;
            TargetItems.Add(new TargetOption(SelectedTargetKind.Value, i.Id, name));
        }
    }

    [RelayCommand]
    private Task SendAsync() => RunAsync(async () =>
    {
        ResultText = null;
        if (_meta == null) { ErrorMessage = LocalizationManager.T("Broadcast_OnlineOnly"); return; }
        if (string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Body)) { ErrorMessage = LocalizationManager.T("Broadcast_TitleBodyRequired"); return; }
        if (SelectedCategory == null || SelectedPriority == null || SelectedTargetKind == null) { ErrorMessage = LocalizationManager.T("Broadcast_Incomplete"); return; }
        var ids = TargetItems.Where(t => t.Selected).Select(t => t.Id).ToList();
        if (TargetNeedsItems && ids.Count == 0) { ErrorMessage = LocalizationManager.T("Broadcast_TargetRequired"); return; }
        DateTime? scheduledUtc = null;
        if (Schedule && CanSchedule)
        {
            var local = ScheduleDate.Date + ScheduleTime;
            if (local <= DateTime.Now) { ErrorMessage = LocalizationManager.T("Broadcast_ScheduleFuture"); return; }
            scheduledUtc = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
        }
        DateTime? expiresUtc = SetExpiry ? DateTime.SpecifyKind(ExpiryDate.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Local).ToUniversalTime() : null;
        if (expiresUtc != null && expiresUtc <= (scheduledUtc ?? DateTime.UtcNow)) { ErrorMessage = LocalizationManager.T("Broadcast_ExpiryAfterSend"); return; }
        if (!await Dialogs.ConfirmAsync(LocalizationManager.T(SelectedPriority.Value == BroadcastPriority.Emergency ? "Broadcast_ConfirmEmergency" : "Broadcast_Confirm"))) return;

        var request = new BroadcastCreateRequest
        {
            BroadcastId = _broadcastId, Title = Title.Trim(), Body = Body.Trim(), CategoryId = SelectedCategory.Value.CategoryId,
            Priority = SelectedPriority.Value, RequireAck = RequireAck, ScheduledUtc = scheduledUtc, ExpiresUtc = expiresUtc,
            Targets = new[] { new BroadcastTargetDto { Kind = SelectedTargetKind.Value, Ids = TargetNeedsItems ? ids : Array.Empty<int>() } },
            DeviceCreatedUtc = DateTime.UtcNow
        };
        var result = await _broadcasts.CreateAsync(request, CancellationToken.None);
        if (result == null)
        {
            _sync.Trigger("broadcast-create");
            ResultText = LocalizationManager.T("Broadcast_Queued");
        }
        else
        {
            ResultText = LocalizationManager.F(result.ScheduledUtc != null ? "Broadcast_Scheduled" : "Broadcast_Sent", result.ResolvedRecipientCount)
                         + (result.AlreadyExisted ? "\n" + LocalizationManager.T("Broadcast_AlreadyExisted") : "");
        }
        await Dialogs.AlertAsync(ResultText);
        // A new message gets a new id; the same id would be an idempotent replay.
        _broadcastId = Guid.NewGuid();
        Title = "";
        Body = "";
        foreach (var t in TargetItems) t.Selected = false;
        ResultText = null;
        await Shell.Current.GoToAsync("..");
    }, showAlert: true);
}

// ====================================================================================================== reports

public sealed partial class SentRow : ObservableObject
{
    public SentRow(BroadcastSentItemDto s) => S = s;
    public BroadcastSentItemDto S { get; }
    [ObservableProperty] private string? _reportText;
    [ObservableProperty] private bool _expanded;

    public string Title => S.Title;
    public string Meta => string.Join(" • ", new[]
    {
        S.CategoryName, LocalizationManager.T("Priority_" + S.Priority), LocalizationManager.T("BroadcastStatus_" + S.Status),
        (S.SentUtc ?? S.ScheduledUtc ?? S.CreatedUtc) is DateTime t ? DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM yyyy HH:mm", LocalizationManager.Instance.Culture) : null
    }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public string Counts => LocalizationManager.F("Broadcast_Counts", S.Counts.Recipients, S.Counts.Delivered, S.Counts.Read,
        S.RequireAck ? S.Counts.Acknowledged.ToString(CultureInfo.InvariantCulture) : "—", S.Counts.Failed, S.Counts.Pending);
}

/// <summary>Sent broadcasts and per-broadcast delivery report. "Delivered" = fetched by the app (provider acceptance is not delivery).</summary>
public sealed partial class BroadcastReportsViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.BroadcastReports;

    private readonly BroadcastService _broadcasts;

    public BroadcastReportsViewModel(BroadcastService broadcasts) => _broadcasts = broadcasts;

    public ObservableCollection<SentRow> Items { get; } = new();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;

    public override Task OnAppearingAsync() => Items.Count == 0 ? RefreshAsync() : Task.CompletedTask;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) { ErrorMessage = LocalizationManager.T("Broadcast_OnlineOnly"); return; }
            var list = await _broadcasts.GetSentAsync(CancellationToken.None) ?? new();
            Items.Clear();
            foreach (var s in list.OrderByDescending(s => s.CreatedUtc)) Items.Add(new SentRow(s));
            IsEmpty = Items.Count == 0;
            ErrorMessage = null;
        }
        catch (ApiException ex) { ErrorMessage = ex.IsTransient ? LocalizationManager.T("Err_Network") : ex.Message; }
        finally { IsRefreshing = false; }
    }

    [RelayCommand]
    private Task OpenAsync(SentRow? row) => RunAsync(async () =>
    {
        if (row == null) return;
        row.Expanded = !row.Expanded;
        if (!row.Expanded || row.ReportText != null) return;
        var r = await _broadcasts.GetReportAsync(row.S.BroadcastId, CancellationToken.None);
        if (r == null) return;
        var lines = r.Recipients.OrderBy(x => x.FullName).Take(200).Select(x =>
            $"{x.FullName} ({x.EmployeeCode}): {LocalizationManager.T("Delivery_" + x.DeliveryStatus)}"
            + (x.ReadUtc != null ? " • " + LocalizationManager.T("Inbox_Read") : "")
            + (x.AcknowledgedUtc != null ? " • " + LocalizationManager.T("Inbox_Acknowledged") : "")
            + (string.IsNullOrWhiteSpace(x.LastError) ? "" : " • " + x.LastError));
        row.ReportText = r.Body + "\n\n" + string.Join("\n", lines);
    }, showAlert: true);
}

// ====================================================================================================== team tracking

public sealed record TeamRow(LiveLocationDto L)
{
    public string Name => $"{L.FullName} ({L.EmployeeCode})";
    public string Status => LocalizationManager.T("Live_" + L.Status) + (L.OnDuty ? "" : " • " + LocalizationManager.T("Home_OffDuty"));
    public string Detail => string.Join(" • ", new[]
    {
        L.Department,
        L.LastFixUtc is DateTime f ? LocalizationManager.F("Team_LastFix", DateTime.SpecifyKind(f, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture)) : LocalizationManager.T("Team_NoFix"),
        L.BatteryPercent is int b ? $"🔋 {b}%" : null,
        L.MockSignal ? LocalizationManager.T("Team_MockSignal") : null
    }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>Live status of the team (tracking.view.live, scoped server-side). A list, no map.</summary>
public sealed partial class TeamTrackingViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.TeamTracking;

    private readonly ApiClient _api;

    public TeamTrackingViewModel(ApiClient api) => _api = api;

    public ObservableCollection<TeamRow> Items { get; } = new();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _onDutyOnly = true;

    partial void OnOnDutyOnlyChanged(bool value) => _ = RefreshAsync();

    public override Task OnAppearingAsync() => RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) { ErrorMessage = LocalizationManager.T("Broadcast_OnlineOnly"); return; }
            var list = await _api.GetAsync<List<LiveLocationDto>>($"{ApiRoutes.Tracking.Latest}?onDutyOnly={(OnDutyOnly ? "true" : "false")}", ct: CancellationToken.None) ?? new();
            Items.Clear();
            foreach (var l in list.OrderBy(l => l.FullName)) Items.Add(new TeamRow(l));
            IsEmpty = Items.Count == 0;
            ErrorMessage = null;
        }
        catch (ApiException ex) { ErrorMessage = ex.IsTransient ? LocalizationManager.T("Err_Network") : ex.Message; }
        finally { IsRefreshing = false; }
    }
}
