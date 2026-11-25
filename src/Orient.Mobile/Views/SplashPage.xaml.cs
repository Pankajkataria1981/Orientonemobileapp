using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class SplashPage : ViewModelPage
{
    public SplashPage(SplashViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
