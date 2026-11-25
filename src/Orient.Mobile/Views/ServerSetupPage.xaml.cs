using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class ServerSetupPage : ViewModelPage
{
    public ServerSetupPage(ServerSetupViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
