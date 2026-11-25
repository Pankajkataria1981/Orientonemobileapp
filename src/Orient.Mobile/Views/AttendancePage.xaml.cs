using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class AttendancePage : ViewModelPage
{
    public AttendancePage(AttendanceViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
