using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class VisitsPage : ViewModelPage
{
    public VisitsPage(VisitsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
