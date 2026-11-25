using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class ChangePasswordPage : ViewModelPage
{
    public ChangePasswordPage(ChangePasswordViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
