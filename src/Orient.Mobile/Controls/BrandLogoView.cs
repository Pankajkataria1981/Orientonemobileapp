namespace Orient.Mobile.Controls;

/// <summary>
/// The OrientOne "OF" mark drawn in vector form. The globe (the "O") spins on its tilted axis while
/// <see cref="IsSpinning"/> is true — used on the start screen and while sign-in / unlock is working.
/// Geometry and colours are identical to tools/generate_brand.py (static icons, splash, portal logo).
/// The animation timer runs only while the view is on screen and spinning (no background battery use).
/// </summary>
public sealed class BrandLogoView : GraphicsView
{
    public static readonly BindableProperty IsSpinningProperty = BindableProperty.Create(
        nameof(IsSpinning), typeof(bool), typeof(BrandLogoView), false, propertyChanged: (b, _, _) => ((BrandLogoView)b).UpdateTimer());

    public static readonly BindableProperty ShowLetterProperty = BindableProperty.Create(
        nameof(ShowLetter), typeof(bool), typeof(BrandLogoView), true,
        propertyChanged: (b, _, n) => { var v = (BrandLogoView)b; v._drawable.ShowLetter = (bool)n; v.Invalidate(); });

    /// <summary>Seconds for one full turn of the globe.</summary>
    public static readonly BindableProperty TurnSecondsProperty = BindableProperty.Create(
        nameof(TurnSeconds), typeof(double), typeof(BrandLogoView), 2.6);

    private readonly BrandLogoDrawable _drawable = new();
    private IDispatcherTimer? _timer;
    private DateTime _lastTick;
    private bool _onScreen;

    public BrandLogoView()
    {
        Drawable = _drawable;
        BackgroundColor = Colors.Transparent;
        InputTransparent = true;
        SemanticProperties.SetDescription(this, "OrientOne");
        Loaded += (_, _) => { _onScreen = true; UpdateTimer(); };
        Unloaded += (_, _) => { _onScreen = false; UpdateTimer(); };
    }

    public bool IsSpinning { get => (bool)GetValue(IsSpinningProperty); set => SetValue(IsSpinningProperty, value); }
    public bool ShowLetter { get => (bool)GetValue(ShowLetterProperty); set => SetValue(ShowLetterProperty, value); }
    public double TurnSeconds { get => (double)GetValue(TurnSecondsProperty); set => SetValue(TurnSecondsProperty, value); }

    private void UpdateTimer()
    {
        var run = IsSpinning && _onScreen && Dispatcher is not null;
        if (run && _timer is null)
        {
            _lastTick = DateTime.UtcNow;
            _timer = Dispatcher!.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(16);
            _timer.Tick += OnTick;
            _timer.Start();
        }
        else if (!run && _timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Min((now - _lastTick).TotalSeconds, 0.1);   // no jump after the app was paused
        _lastTick = now;
        _drawable.Phase = (_drawable.Phase + 360.0 * dt / Math.Max(0.5, TurnSeconds)) % 360.0;
        Invalidate();
    }
}

/// <summary>Draws the OF mark in the 640 × 442 design frame, scaled to fit and centred.</summary>
public sealed class BrandLogoDrawable : IDrawable
{
    // --- keep in sync with tools/generate_brand.py ---
    private const float Cx = 232f, Cy = 246f, R = 166f;
    private const float LatticeR = R * 0.985f;   // keeps the round line ends under the rim stroke
    private const double TiltDeg = 24, RollDeg = 26, StepDeg = 15;
    private const int Samples = 48;
    private static readonly RectF FullBox = new(56, 70, 580, 352);
    private static readonly PointF[] FOutline =
    {
        new(392, 84), new(626, 84), new(612, 148), new(462, 148), new(452, 210),
        new(576, 210), new(564, 272), new(442, 272), new(420, 398), new(338, 398),
    };
    private static readonly PointF FC1 = new(416, 335), FC2 = new(436, 175), FEnd = new(392, 84);
    private static readonly RectF FBox = new(338, 84, 288, 314);

    private static readonly Color Front = Color.FromArgb("#E8372E");
    private static readonly Color FrontEdge = Color.FromArgb("#7E0E0E");
    private static readonly Color Back = Color.FromArgb("#4D8A1A16");      // #8A1A16 at 30 %
    private static readonly double SinT = Math.Sin(TiltDeg * Math.PI / 180), CosT = Math.Cos(TiltDeg * Math.PI / 180);
    private static readonly double SinR = Math.Sin(RollDeg * Math.PI / 180), CosR = Math.Cos(RollDeg * Math.PI / 180);

    private static readonly RadialGradientPaint SpherePaint = new(new[]
    {
        new PaintGradientStop(0f, Color.FromArgb("#5C1010")),
        new PaintGradientStop(0.55f, Color.FromArgb("#260505")),
        new PaintGradientStop(1f, Color.FromArgb("#080101")),
    }, new Point(0.38, 0.34), 0.75);

    private static readonly RadialGradientPaint ShinePaint = new(new[]
    {
        new PaintGradientStop(0f, Color.FromRgba(255, 255, 255, 77)),
        new PaintGradientStop(1f, Color.FromRgba(255, 255, 255, 0)),
    }, new Point(0.32, 0.26), 0.42);

    private static readonly LinearGradientPaint FPaint = new(new[]
    {
        new PaintGradientStop(0f, Color.FromArgb("#F25A4C")),
        new PaintGradientStop(0.45f, Color.FromArgb("#D9271F")),
        new PaintGradientStop(1f, Color.FromArgb("#A3121A")),
    }, new Point(0, 0), new Point(0.35, 1));

    /// <summary>Spin angle in degrees.</summary>
    public double Phase { get; set; } = 8;
    public bool ShowLetter { get; set; } = true;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var box = ShowLetter ? FullBox : new RectF(Cx - R - 4, Cy - R - 4, 2 * R + 8, 2 * R + 8);
        if (dirtyRect.Width <= 0 || dirtyRect.Height <= 0) return;
        var s = Math.Min(dirtyRect.Width / box.Width, dirtyRect.Height / box.Height);
        canvas.SaveState();
        canvas.Translate(dirtyRect.X + (dirtyRect.Width - box.Width * s) / 2 - box.X * s,
                         dirtyRect.Y + (dirtyRect.Height - box.Height * s) / 2 - box.Y * s);
        canvas.Scale(s, s);

        DrawGlobe(canvas);
        if (ShowLetter) DrawLetter(canvas);
        canvas.RestoreState();
    }

    private void DrawGlobe(ICanvas canvas)
    {
        var sphereRect = new RectF(Cx - R, Cy - R, 2 * R, 2 * R);
        var w = R * 0.030f;

        canvas.SetFillPaint(SpherePaint, sphereRect);
        canvas.FillCircle(Cx, Cy, R);

        BuildLattice(Phase, out var front, out var back);
        // No ClipPath here: on Android it suppressed the lattice entirely. The rim stroke below covers the line ends.
        canvas.SaveState();
        canvas.StrokeLineCap = LineCap.Round;
        canvas.StrokeLineJoin = LineJoin.Round;
        canvas.StrokeColor = Back; canvas.StrokeSize = w * 0.6f;
        foreach (var run in back) DrawPolyline(canvas, run);
        canvas.StrokeColor = FrontEdge; canvas.StrokeSize = w * 1.6f;
        foreach (var run in front) DrawPolyline(canvas, run);
        canvas.StrokeColor = Front; canvas.StrokeSize = w;
        foreach (var run in front) DrawPolyline(canvas, run);
        canvas.RestoreState();

        canvas.StrokeColor = Front; canvas.StrokeSize = w * 0.9f;
        canvas.DrawCircle(Cx, Cy, R - w * 0.4f);
        canvas.SetFillPaint(ShinePaint, sphereRect);
        canvas.FillCircle(Cx, Cy, R);
    }

    private static void DrawLetter(ICanvas canvas)
    {
        var p = new PathF();
        p.MoveTo(FOutline[0]);
        for (var i = 1; i < FOutline.Length; i++) p.LineTo(FOutline[i]);
        p.CurveTo(FC1, FC2, FEnd);
        p.Close();
        canvas.SetFillPaint(FPaint, FBox);
        canvas.FillPath(p);
        canvas.StrokeColor = Color.FromArgb("#8C1015");
        canvas.StrokeSize = 2.5f;
        canvas.StrokeLineJoin = LineJoin.Round;
        canvas.DrawPath(p);
    }

    // Open polylines are drawn as line segments: stroking an open PathF in a GraphicsView rendered
    // nothing on Android (verified on an Android 14 emulator), while DrawLine is reliable.
    private static void DrawPolyline(ICanvas canvas, List<PointF> run)
    {
        for (var i = 1; i < run.Count; i++) canvas.DrawLine(run[i - 1], run[i]);
    }

    /// <summary>Meridians and parallels split into the visible (front) and hidden (back) halves.</summary>
    private static void BuildLattice(double phase, out List<List<PointF>> front, out List<List<PointF>> back)
    {
        front = new List<List<PointF>>(48);
        back = new List<List<PointF>>(48);
        var meridians = (int)(360 / StepDeg);
        for (var i = 0; i < meridians; i++)
        {
            var lon = i * StepDeg;
            Trace(k => (-90 + 180.0 * k / Samples, lon), phase, front, back);
        }
        for (var lat = -90 + StepDeg; lat < 90 - 1e-6; lat += StepDeg)
        {
            var la = lat;
            Trace(k => (la, 360.0 * k / Samples), phase, front, back);
        }
    }

    private static void Trace(Func<int, (double Lat, double Lon)> at, double phase, List<List<PointF>> front, List<List<PointF>> back)
    {
        bool? prevFront = null;
        List<PointF>? run = null;
        for (var k = 0; k <= Samples; k++)
        {
            var (lat, lon) = at(k);
            var (x, y, z) = Project(lat, lon, phase);
            var pt = new PointF(Cx + LatticeR * (float)x, Cy - LatticeR * (float)y);
            var isFront = z > 0;
            if (prevFront != isFront)
            {
                if (run is { Count: > 1 }) (prevFront == true ? front : back).Add(run);
                run = new List<PointF>(Samples + 1) { pt };
            }
            else run!.Add(pt);
            prevFront = isFront;
        }
        if (run is { Count: > 1 }) (prevFront == true ? front : back).Add(run);
    }

    private static (double X, double Y, double Z) Project(double latDeg, double lonDeg, double phase)
    {
        var la = latDeg * Math.PI / 180;
        var lo = (lonDeg + phase) * Math.PI / 180;
        double x = Math.Cos(la) * Math.Sin(lo), y = Math.Sin(la), z = Math.Cos(la) * Math.Cos(lo);
        (y, z) = (y * CosT - z * SinT, y * SinT + z * CosT);
        (x, y) = (x * CosR + y * SinR, -x * SinR + y * CosR);
        return (x, y, z);
    }
}
