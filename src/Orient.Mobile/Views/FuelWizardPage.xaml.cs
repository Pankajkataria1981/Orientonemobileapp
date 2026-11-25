using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class FuelWizardPage : ViewModelPage
{
    public FuelWizardPage(FuelWizardViewModel vm)
    {
        InitializeComponent();
        BindingContext = vm;
        // The toolbar arrow behaves like hardware back: step back, or ask before discarding a captured entry.
        Shell.SetBackButtonBehavior(this, new BackButtonBehavior { Command = new Command(() => _ = vm.GoBackOrLeaveAsync()) });
    }

    /// <summary>Hardware back inside the wizard goes one step back; at step 1 it asks before discarding the entry.</summary>
    protected override bool OnBackButtonPressed()
    {
        if (BindingContext is FuelWizardViewModel vm)
        {
            Dispatcher.Dispatch(() => _ = vm.GoBackOrLeaveAsync());
            return true;
        }
        return base.OnBackButtonPressed();
    }
}
