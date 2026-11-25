using Android.Content.Res;
using Android.Graphics.Drawables;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using AColor = Android.Graphics.Color;

namespace Orient.Mobile.Droid;

/// <summary>
/// OrientOne input look on Android: rounded outlined fields (no Material underline) whose border turns charcoal/red
/// when focused, comfortable padding, and a chevron on pickers so they read as drop-downs, not text boxes.
/// Applied once to every Entry, Editor, Picker, DatePicker and TimePicker.
/// </summary>
public static class InputStyling
{
    private const string Key = "OrientOutlined";

    public static void Apply()
    {
        EntryHandler.Mapper.AppendToMapping(Key, (h, _) => Style(h.PlatformView, false));
        EntryHandler.Mapper.AppendToMapping(nameof(IView.Background), (h, _) => Style(h.PlatformView, false));
        EditorHandler.Mapper.AppendToMapping(Key, (h, _) => Style(h.PlatformView, false));
        EditorHandler.Mapper.AppendToMapping(nameof(IView.Background), (h, _) => Style(h.PlatformView, false));
        PickerHandler.Mapper.AppendToMapping(Key, (h, _) => Style(h.PlatformView, true));
        PickerHandler.Mapper.AppendToMapping(nameof(IView.Background), (h, _) => Style(h.PlatformView, true));
        DatePickerHandler.Mapper.AppendToMapping(Key, (h, _) => Style(h.PlatformView, true));
        DatePickerHandler.Mapper.AppendToMapping(nameof(IView.Background), (h, _) => Style(h.PlatformView, true));
        TimePickerHandler.Mapper.AppendToMapping(Key, (h, _) => Style(h.PlatformView, true));
        TimePickerHandler.Mapper.AppendToMapping(nameof(IView.Background), (h, _) => Style(h.PlatformView, true));
    }

    private static void Style(Android.Widget.TextView view, bool dropDown)
    {
        var ctx = view.Context!;
        var dark = Microsoft.Maui.Controls.Application.Current?.RequestedTheme == AppTheme.Dark;
        float Dp(float v) => v * ctx.Resources!.DisplayMetrics!.Density;

        var fill = AColor.ParseColor(dark ? "#26262C" : "#FFFFFF");
        var border = AColor.ParseColor(dark ? "#3A3A44" : "#D5DCE4");
        var focus = AColor.ParseColor(dark ? "#FF6B5E" : "#1C1C21");

        GradientDrawable Shape(AColor stroke, float width)
        {
            var g = new GradientDrawable();
            g.SetShape(ShapeType.Rectangle);
            g.SetCornerRadius(Dp(12));
            g.SetColor(fill);
            g.SetStroke((int)Dp(width), stroke);
            return g;
        }

        var states = new StateListDrawable();
        states.AddState(new[] { Android.Resource.Attribute.StateFocused }, Shape(focus, 2));
        states.AddState(System.Array.Empty<int>(), Shape(border, 1));
        view.Background = states;
        view.BackgroundTintList = null;

        var h = (int)Dp(14);
        var v = (int)Dp(dropDown ? 14 : 12);
        view.SetPadding(h, v, (int)Dp(dropDown ? 40 : 14), v);

        if (dropDown)
        {
            var chevron = ctx.GetDrawable(Resource.Drawable.ic_chevron_down);
            if (chevron != null)
            {
                chevron.SetTint(AColor.ParseColor(dark ? "#9AAABB" : "#5B6B7C"));
                view.SetCompoundDrawablesRelativeWithIntrinsicBounds(null, null, chevron, null);
                view.CompoundDrawablePadding = (int)Dp(8);
            }
        }
    }
}
