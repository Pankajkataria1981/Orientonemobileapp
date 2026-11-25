using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class MyRoutePage : ViewModelPage
{
    public MyRoutePage(MyRouteViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
