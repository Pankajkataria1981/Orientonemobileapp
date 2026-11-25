using Orient.Mobile.ViewModels;

namespace Orient.Mobile.Views;

public partial class LocationPanelView : ContentView
{
    public LocationPanelView() => InitializeComponent();

    private async void OnRefresh(object? sender, EventArgs e)
    {
        if (BindingContext is LocationPanel panel && !panel.IsAcquiring) await panel.AcquireAsync();
    }
}
