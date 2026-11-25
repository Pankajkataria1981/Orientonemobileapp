using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Api;
using Orient.Mobile.Services.Enterprise;
using P = Orient.Domain.Permissions;

namespace Orient.Mobile.ViewModels;

/// <summary>
/// Salary slips entry (menu route "salaryslips"): device unlock first, then Card Number + Date of Birth + Date of Joining.
/// One generic error message; lockout time shown when the server returns it. The grant stays in memory only.
/// </summary>
public sealed partial class SalarySlipVerifyViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.SalarySlips;

    private readonly SalarySlipService _slips;

    public SalarySlipVerifyViewModel(SalarySlipService slips) => _slips = slips;

    [ObservableProperty] private string _cardNumber = "";
    [ObservableProperty] private DateTime _dateOfBirth = DateTime.Today.AddYears(-30);
    [ObservableProperty] private DateTime _dateOfJoining = DateTime.Today.AddYears(-1);
    [ObservableProperty] private string? _lockText;
    [ObservableProperty] private bool _unlocked;
    [ObservableProperty] private bool _offline;
    public DateTime MaxDate => DateTime.Today;

    public override async Task OnAppearingAsync()
    {
        Offline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet;
        Unlocked = await _slips.EnsureDeviceUnlockAsync(CancellationToken.None);
        if (!Unlocked)
        {
            await Shell.Current.GoToAsync("..");
            return;
        }
        // No verification needed (setting), a valid grant, or offline with the encrypted cache ⇒ straight to the list.
        if (!_slips.VerificationRequired || _slips.HasValidGrant || (Offline && _slips.OfflineCacheEnabled))
            await Shell.Current.GoToAsync("../" + Routes.SalaryList);
    }

    [RelayCommand]
    private Task VerifyAsync() => RunAsync(async () =>
    {
        LockText = null;
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) { ErrorMessage = LocalizationManager.T("Salary_OfflineUnavailable"); return; }
        if (string.IsNullOrWhiteSpace(CardNumber)) { ErrorMessage = LocalizationManager.T("Salary_CardRequired"); return; }
        var r = await _slips.VerifyAsync(CardNumber, DateOfBirth, DateOfJoining, CancellationToken.None);
        CardNumber = ""; // never kept on screen after an attempt
        if (!r.Verified)
        {
            ErrorMessage = r.Message;
            if (r.LockedUntilUtc is DateTime until) LockText = LocalizationManager.F("Salary_LockedUntil", Local(until, "dd MMM HH:mm"));
            return;
        }
        await Shell.Current.GoToAsync("../" + Routes.SalaryList);
    });
}

public sealed record SlipRow(SalaryMonthRow M, bool CanDownload, bool Cached)
{
    public string MonthText => new DateTime(M.Year, M.Month, 1).ToString("MMMM yyyy", LocalizationManager.Instance.Culture);
    public string StatusText => M.Available ? LocalizationManager.T("Salary_Available") + (Cached ? " • " + LocalizationManager.T("Salary_OnDevice") : "")
        : LocalizationManager.T("Salary_NotAvailable");
    public bool Available => M.Available;
    public bool ShowDownload => M.Available && CanDownload;
}

/// <summary>Months newest first; View (in a PDF viewer, temporary copy deleted afterwards) and Download (salaryslip.download only).</summary>
public sealed partial class SalarySlipListViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.SalarySlips;

    private readonly SalarySlipService _slips;
    private readonly AccessService _access;
    private readonly SettingsService _settings;
    private SalarySlipListResponse? _list;

    public SalarySlipListViewModel(SalarySlipService slips, AccessService access, SettingsService settings)
    {
        _slips = slips;
        _access = access;
        _settings = settings;
    }

    public ObservableCollection<SlipRow> Items { get; } = new();
    [ObservableProperty] private string? _infoText;
    [ObservableProperty] private bool _isEmpty;

    public override async Task OnAppearingAsync()
    {
        // The employee is back from the PDF viewer: the temporary copy is removed now.
        _slips.CleanupViewFolder(TimeSpan.Zero);
        if (!await _slips.EnsureDeviceUnlockAsync(CancellationToken.None)) { await Shell.Current.GoToAsync(".."); return; }
        await LoadAsync();
    }

    public override void OnDisappearing() => _slips.CleanupViewFolder(TimeSpan.FromSeconds(30));

    private async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            var online = Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
            if (online && _slips.VerificationRequired && !_slips.HasValidGrant)
            {
                await Shell.Current.GoToAsync("../" + Routes.SalarySlips); // grant expired ⇒ verify again
                return;
            }
            var (list, fromCache) = await _slips.ListAsync(CancellationToken.None);
            _list = list;
            Items.Clear();
            if (list == null)
            {
                InfoText = LocalizationManager.T("Salary_OfflineUnavailable");
                IsEmpty = true;
                return;
            }
            var canDownload = list.CanDownload && _settings.Current.GetBool(SettingKeys.SalarySlipDownloadEnabled) && _access.Has(P.SalarySlipDownload) && !fromCache;
            var months = list.HistoryMonths > 0 ? list.HistoryMonths : _settings.Current.GetInt(SettingKeys.SalarySlipHistoryMonths, 1, 36);
            foreach (var m in SalarySlipMonths.Build(months, DateTime.Today, list.Items))
                Items.Add(new SlipRow(m, canDownload, m.Slip != null && _slips.IsCached(m.Slip.SalarySlipId)));
            IsEmpty = Items.Count == 0;
            InfoText = fromCache ? LocalizationManager.T("Salary_FromCache")
                : _slips.GrantExpiresUtc is DateTime exp ? LocalizationManager.F("Salary_GrantUntil", Local(exp, "HH:mm")) : null;
        });
    }

    [RelayCommand]
    private Task ViewAsync(SlipRow? row) => RunAsync(async () =>
    {
        if (row?.M.Slip is not { } slip || !row.Available) return;
        try
        {
            var opened = await _slips.ViewAsync(slip, _list?.OfflineCacheEnabled == true, CancellationToken.None);
            if (!opened) await Dialogs.AlertAsync(LocalizationManager.T("Salary_NoViewer"));
        }
        catch (ApiException ex) when (ex.Kind is ApiErrorKind.Forbidden or ApiErrorKind.Unauthorized)
        {
            _slips.ClearGrant();
            ErrorMessage = LocalizationManager.T("Salary_VerifyAgain");
        }
        catch (ApiException ex) when (ex.Kind is ApiErrorKind.NotFound or ApiErrorKind.Conflict)
        {
            ErrorMessage = LocalizationManager.T("Salary_SlipUnavailable");
        }
    }, showAlert: true);

    [RelayCommand]
    private Task DownloadAsync(SlipRow? row) => RunAsync(async () =>
    {
        if (row?.M.Slip is not { } slip || !row.ShowDownload) return;
        if (!_access.Has(P.SalarySlipDownload)) { ErrorMessage = LocalizationManager.T("Access_Denied"); return; }
        try
        {
            var where = await _slips.SaveToDownloadsAsync(slip, CancellationToken.None);
            await Dialogs.AlertAsync(LocalizationManager.F("Salary_Downloaded", where));
        }
        catch (ApiException ex) when (ex.Kind is ApiErrorKind.Forbidden or ApiErrorKind.Unauthorized)
        {
            _slips.ClearGrant();
            ErrorMessage = LocalizationManager.T("Salary_VerifyAgain");
        }
        catch (ApiException ex) when (ex.Kind is ApiErrorKind.NotFound or ApiErrorKind.Conflict)
        {
            ErrorMessage = LocalizationManager.T("Salary_SlipUnavailable");
        }
        catch (UnauthorizedAccessException ex)
        {
            ErrorMessage = ex.Message;
        }
    }, showAlert: true);
}
