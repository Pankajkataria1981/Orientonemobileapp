using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace Orient.Mobile.Services;

/// <summary>
/// Runtime-switchable localisation over Resources/Strings/AppResources(.hi).resx.
/// XAML binds with {loc:Tr Key}; code uses LocalizationManager.T("Key").
/// Changing <see cref="CurrentLanguage"/> raises PropertyChanged("Item[]") so every bound label updates immediately.
/// </summary>
public sealed class LocalizationManager : INotifyPropertyChanged
{
    private const string PrefKey = "orient.ui_language";

    // NOTE: these two must be declared BEFORE Instance — the constructor reads Supported, and static field
    // initializers run in textual order, so Instance = new() would see a null Supported if it came first.
    /// <summary>Language codes, in cycle order. "hi-Latn" is Hinglish (Hindi in Latin script).</summary>
    public static IReadOnlyList<string> Supported { get; } = new[] { "en", "hi", "hi-Latn" };

    /// <summary>Display names for a picker, aligned 1:1 with <see cref="Supported"/> (each shown in its own script).</summary>
    public static IReadOnlyList<string> Names { get; } = new[] { "English", "हिन्दी", "Hinglish" };

    public static LocalizationManager Instance { get; } = new();

    private readonly ResourceManager _rm = new("Orient.Mobile.Resources.Strings.AppResources", typeof(LocalizationManager).Assembly);
    private CultureInfo _culture;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? LanguageChanged;

    private LocalizationManager()
    {
        var saved = Preferences.Default.Get(PrefKey, "");
        _culture = MakeCulture(Supported.Contains(saved) ? saved : "en");
        Apply();
    }

    /// <summary>Builds a culture, falling back to English if a device's runtime does not recognise the code (e.g. hi-Latn).</summary>
    private static CultureInfo MakeCulture(string code)
    {
        try { return new CultureInfo(code); }
        catch (CultureNotFoundException) { return new CultureInfo("en"); }
    }

    // Culture.Name is "en" / "hi" / "hi-Latn" — unlike TwoLetterISOLanguageName, this keeps Hinglish distinct from Hindi.
    public string CurrentLanguage => _culture.Name;
    public CultureInfo Culture => _culture;

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        try
        {
            return _rm.GetString(key, _culture) ?? _rm.GetString(key, CultureInfo.InvariantCulture) ?? key;
        }
        catch (MissingManifestResourceException)
        {
            return key;
        }
    }

    public static string T(string key) => Instance.Get(key);
    public static string F(string key, params object?[] args) => string.Format(Instance._culture, Instance.Get(key), args);

    public void SetLanguage(string language)
    {
        if (!Supported.Contains(language) || language == CurrentLanguage) return;
        _culture = MakeCulture(language);
        Preferences.Default.Set(PrefKey, language);
        Apply();
        // MAUI re-reads indexer bindings ([Key]) reliably only on "Item", "Item[]" or the "everything changed" signal
        // (empty name); raise all of them so labels set with {loc:Tr} switch language without restarting the app.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Index into <see cref="Supported"/> / <see cref="Names"/> of the active language (for a picker).</summary>
    public int CurrentIndex
    {
        get { var i = Supported.ToList().IndexOf(CurrentLanguage); return i < 0 ? 0 : i; }
        set { if (value >= 0 && value < Supported.Count) SetLanguage(Supported[value]); }
    }

    /// <summary>Cycles English → Hindi → Hinglish → English (used by the compact pre-login language button).</summary>
    public void Toggle() => CurrentIndex = (CurrentIndex + 1) % Supported.Count;

    private void Apply()
    {
        // UI culture drives resource lookup; number/date formatting stays invariant-safe where parsed.
        CultureInfo.DefaultThreadCurrentUICulture = _culture;
        CultureInfo.CurrentUICulture = _culture;
    }
}

/// <summary>XAML markup: Text="{loc:Tr Login_Title}". Produces a live binding so language switches apply instantly.</summary>
[ContentProperty(nameof(Key))]
[AcceptEmptyServiceProvider]
public sealed class TrExtension : IMarkupExtension<BindingBase>
{
    public string Key { get; set; } = "";
    public string? StringFormat { get; set; }

    public BindingBase ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]", BindingMode.OneWay, source: LocalizationManager.Instance, stringFormat: StringFormat);

    object IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => ProvideValue(serviceProvider);
}
