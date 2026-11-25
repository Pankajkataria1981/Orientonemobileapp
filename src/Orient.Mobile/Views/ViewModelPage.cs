using Orient.Mobile.Services;
using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

/// <summary>Base page: checks the page permission (deep-link protection), then forwards appearing/disappearing to the view model.</summary>
public class ViewModelPage : ContentPage
{
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is BaseViewModel vm)
        {
            try
            {
                if (vm.MenuKey is string key && !await PageGuard.CheckAsync(key)) return;
                await vm.OnAppearingAsync();
            }
            catch (Exception ex) { vm.ErrorMessage = ex.Message; }
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        (BindingContext as BaseViewModel)?.OnDisappearing();
    }
}
