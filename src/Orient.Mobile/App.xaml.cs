using Orient.Mobile.Services;

namespace Orient.Mobile;

public partial class App : Microsoft.Maui.Controls.Application
{
    private readonly IServiceProvider _services;

    public App(IServiceProvider services)
    {
        _services = services;
        InitializeComponent();
        // Ensure the saved UI language is applied before the first page is built.
        _ = LocalizationManager.Instance.CurrentLanguage;
    }

    protected override Window CreateWindow(IActivationState? activationState) =>
        new(_services.GetRequiredService<AppShell>()) { Title = LocalizationManager.T("App_Name") };

    protected override void OnResume()
    {
        base.OnResume();
        _services.GetRequiredService<AppFlow>().OnResume();
    }
}
