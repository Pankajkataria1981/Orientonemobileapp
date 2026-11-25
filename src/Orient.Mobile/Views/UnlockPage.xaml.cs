using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class UnlockPage : ViewModelPage
{
    public UnlockPage(UnlockViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
