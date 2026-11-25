using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class FuelHistoryPage : ViewModelPage
{
    public FuelHistoryPage(FuelHistoryViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
