namespace Orient.Mobile.Controls;

/// <summary>Reusable friendly empty-state (icon + optional title + message) for CollectionView.EmptyView.</summary>
public partial class EmptyStateView : ContentView
{
    public EmptyStateView() => InitializeComponent();

    public static readonly BindableProperty IconProperty =
        BindableProperty.Create(nameof(Icon), typeof(ImageSource), typeof(EmptyStateView));

    public static readonly BindableProperty TitleProperty =
        BindableProperty.Create(nameof(Title), typeof(string), typeof(EmptyStateView), default(string),
            propertyChanged: (b, _, _) => ((EmptyStateView)b).OnPropertyChanged(nameof(HasTitle)));

    public static readonly BindableProperty MessageProperty =
        BindableProperty.Create(nameof(Message), typeof(string), typeof(EmptyStateView));

    public ImageSource? Icon { get => (ImageSource?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Message { get => (string?)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }

    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);
}
