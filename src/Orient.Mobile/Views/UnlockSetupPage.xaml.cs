using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class UnlockSetupPage : ViewModelPage
{
    public UnlockSetupPage(UnlockSetupViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
