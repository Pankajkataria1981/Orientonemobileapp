using System.Globalization;
using Orient.Domain;
using Orient.Mobile.Services;

namespace Orient.Mobile.Converters;

/// <summary>SyncStatus → localised label. Server states are shown only when the server reported them.</summary>
public sealed class SyncStatusTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is SyncStatus s ? LocalizationManager.T("Status_" + s) : "";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class SyncStatusColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value is SyncStatus s ? s switch
        {
            SyncStatus.SavedOnDevice or SyncStatus.PendingUpload or SyncStatus.Uploading => "StatusPending",
            SyncStatus.ReceivedByServer => "StatusReceived",
            SyncStatus.UnderVerification => "StatusVerifying",
            SyncStatus.Verified => "StatusVerified",
            SyncStatus.Flagged => "StatusFlagged",
            SyncStatus.Rejected or SyncStatus.UploadError => "StatusRejected",
            _ => "StatusPending"
        } : "StatusPending";
        return Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var c) == true ? c : Colors.Gray;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Enum → localised label using a key prefix passed as ConverterParameter (e.g. "AttCat_").</summary>
public sealed class EnumTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value == null ? "" : LocalizationManager.T($"{parameter}{value}");

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>UTC DateTime → device local time string. ConverterParameter = .NET format (default "dd MMM yyyy HH:mm").</summary>
public sealed class UtcToLocalConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        DateTime? utc = value switch
        {
            DateTime d => d,
            DateTimeOffset o => o.UtcDateTime,
            _ => null
        };
        if (utc == null || utc == DateTime.MinValue || utc == DateTime.MaxValue) return LocalizationManager.T("Common_Never");
        var local = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime();
        return local.ToString(parameter as string ?? "dd MMM yyyy HH:mm", LocalizationManager.Instance.Culture);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>JPEG bytes → ImageSource for in-app previews (bytes stay in memory only).</summary>
public sealed class BytesToImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is byte[] { Length: > 0 } bytes ? ImageSource.FromStream(() => new MemoryStream(bytes)) : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolToColorConverter : IValueConverter
{
    public Color TrueColor { get; set; } = Colors.Green;
    public Color FalseColor { get; set; } = Colors.Red;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? TrueColor : FalseColor;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Permission flag → "Allowed" / "Not allowed" (localised).</summary>
public sealed class AllowedTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        LocalizationManager.T(value is true ? "Perm_Granted" : "Perm_Denied");

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
