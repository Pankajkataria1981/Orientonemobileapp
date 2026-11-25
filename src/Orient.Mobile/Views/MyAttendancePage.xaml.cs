using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class MyAttendancePage : ViewModelPage
{
    public MyAttendancePage(MyAttendanceViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
