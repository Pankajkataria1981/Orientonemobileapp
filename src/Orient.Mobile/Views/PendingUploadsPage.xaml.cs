using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class PendingUploadsPage : ViewModelPage
{
    public PendingUploadsPage(PendingUploadsViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
