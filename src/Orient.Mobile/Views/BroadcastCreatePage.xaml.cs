using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class BroadcastCreatePage : ViewModelPage
{
    public BroadcastCreatePage(BroadcastCreateViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
