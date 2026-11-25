using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class InboxPage : ViewModelPage
{
    public InboxPage(InboxViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
