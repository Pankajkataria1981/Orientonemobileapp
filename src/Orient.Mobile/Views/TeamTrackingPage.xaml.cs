using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class TeamTrackingPage : ViewModelPage
{
    public TeamTrackingPage(TeamTrackingViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
