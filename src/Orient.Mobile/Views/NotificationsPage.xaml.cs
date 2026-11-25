using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class NotificationsPage : ViewModelPage
{
    public NotificationsPage(NotificationsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
