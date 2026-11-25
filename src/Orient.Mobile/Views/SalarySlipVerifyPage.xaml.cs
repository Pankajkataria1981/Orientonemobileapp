using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class SalarySlipVerifyPage : ViewModelPage
{
    public SalarySlipVerifyPage(SalarySlipVerifyViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
