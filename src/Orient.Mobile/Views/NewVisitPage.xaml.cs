using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class NewVisitPage : ViewModelPage
{
    public NewVisitPage(NewVisitViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
