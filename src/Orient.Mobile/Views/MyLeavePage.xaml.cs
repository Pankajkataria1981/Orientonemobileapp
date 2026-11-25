using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class MyLeavePage : ViewModelPage
{
    public MyLeavePage(MyLeaveViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
