using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class PermissionDisclosurePage : ViewModelPage
{
    public PermissionDisclosurePage(PermissionDisclosureViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
