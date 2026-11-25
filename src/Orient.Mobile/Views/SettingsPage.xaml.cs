using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class SettingsPage : ViewModelPage
{
    public SettingsPage(SettingsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
