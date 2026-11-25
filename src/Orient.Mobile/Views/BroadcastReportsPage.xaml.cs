using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class BroadcastReportsPage : ViewModelPage
{
    public BroadcastReportsPage(BroadcastReportsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
