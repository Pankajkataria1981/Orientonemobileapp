namespace Orient.Mobile.Controls;

/// <summary>
/// Makes the text next to a CheckBox or Switch tappable: &lt;Label controls:TapToggle.For="{x:Reference MyCheck}" /&gt;.
/// A small box alone is a poor touch target; tapping the text toggles the control (and its binding) the same way.
/// </summary>
public static class TapToggle
{
    public static readonly BindableProperty ForProperty = BindableProperty.CreateAttached(
        "For", typeof(View), typeof(TapToggle), null, propertyChanged: OnForChanged);

    public static View? GetFor(BindableObject view) => (View?)view.GetValue(ForProperty);
    public static void SetFor(BindableObject view, View? value) => view.SetValue(ForProperty, value);

    private static void OnForChanged(BindableObject bindable, object? oldValue, object? newValue)
    {
        if (bindable is not View view || newValue is null || view.GestureRecognizers.OfType<TapGestureRecognizer>().Any(g => g.ClassId == "TapToggle"))
            return;
        var tap = new TapGestureRecognizer { ClassId = "TapToggle" };
        tap.Tapped += (_, _) =>
        {
            switch (GetFor(view))
            {
                case CheckBox c when c.IsEnabled: c.IsChecked = !c.IsChecked; break;
                case Switch s when s.IsEnabled: s.IsToggled = !s.IsToggled; break;
            }
        };
        view.GestureRecognizers.Add(tap);
    }
}
