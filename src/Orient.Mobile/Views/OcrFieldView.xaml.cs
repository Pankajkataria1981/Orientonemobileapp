namespace Orient.Mobile.Views;

public partial class OcrFieldView : ContentView
{
    public static readonly BindableProperty TitleProperty =
        BindableProperty.Create(nameof(Title), typeof(string), typeof(OcrFieldView), "");

    public static readonly BindableProperty KeyboardProperty =
        BindableProperty.Create(nameof(Keyboard), typeof(Keyboard), typeof(OcrFieldView), Keyboard.Default,
            propertyChanged: (b, _, n) => ((OcrFieldView)b).ValueEntry.Keyboard = (Keyboard)n);

    public OcrFieldView() => InitializeComponent();

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public Keyboard Keyboard
    {
        get => (Keyboard)GetValue(KeyboardProperty);
        set => SetValue(KeyboardProperty, value);
    }
}
