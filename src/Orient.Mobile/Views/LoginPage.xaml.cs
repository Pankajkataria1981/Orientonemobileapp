using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class LoginPage : ViewModelPage
{
    public LoginPage(LoginViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
