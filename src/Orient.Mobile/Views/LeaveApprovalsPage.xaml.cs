using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class LeaveApprovalsPage : ViewModelPage
{
    public LeaveApprovalsPage(LeaveApprovalsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
