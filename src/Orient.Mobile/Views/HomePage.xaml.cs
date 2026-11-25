using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class HomePage : ViewModelPage
{
    public HomePage(HomeViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
