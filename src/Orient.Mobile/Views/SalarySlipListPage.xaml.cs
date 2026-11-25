using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class SalarySlipListPage : ViewModelPage
{
    public SalarySlipListPage(SalarySlipListViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
    }
}
