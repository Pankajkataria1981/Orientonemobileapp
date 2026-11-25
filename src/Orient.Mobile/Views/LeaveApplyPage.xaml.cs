using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class LeaveApplyPage : ViewModelPage
{
    public LeaveApplyPage(LeaveApplyViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
