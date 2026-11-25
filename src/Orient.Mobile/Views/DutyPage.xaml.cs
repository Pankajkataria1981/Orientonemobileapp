using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class DutyPage : ViewModelPage
{
    public DutyPage(DutyViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
