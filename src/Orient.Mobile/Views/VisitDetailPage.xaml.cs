using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class VisitDetailPage : ViewModelPage
{
    public VisitDetailPage(VisitDetailViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
