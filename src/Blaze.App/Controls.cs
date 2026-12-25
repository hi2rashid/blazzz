using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Blaze.App;

/// <summary>A dark trough filled with glowing orange ticks.</summary>
public sealed class LedBar : Control
{
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<LedBar, double>(nameof(Value));
    private const double TICK = 6, GAP = 2, INSET = 3;
    private static readonly Color FROM = Color.Parse("#FF5500"), TO = Color.Parse("#FFA64D");
    private static readonly IBrush TROUGH = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#0D1014"), 0), new GradientStop(Color.Parse("#262C36"), 1) },
    };
    private static readonly IPen RIM = new Pen(new SolidColorBrush(Color.Parse("#4A5362")));

    static LedBar()
    {
        AffectsRender<LedBar>(ValueProperty);
        HeightProperty.OverrideDefaultValue<LedBar>(16);
    }

    /// <summary>0 to 100.</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Rect all = new Rect(Bounds.Size).Deflate(0.5);
        double radius = all.Height / 2;
        context.DrawRectangle(TROUGH, RIM, new RoundedRect(all, radius));
        Rect inside = all.Deflate(INSET);
        double fill = Math.Clamp(Value, 0, 100) / 100 * inside.Width;
        if (double.IsFinite(fill) == false || fill < 1)
        {
            return;
        }

        Rect lit = inside.WithWidth(Math.Max(fill, TICK));
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 255, 106, 0)), null, new RoundedRect(lit, inside.Height / 2),
            new BoxShadows(new BoxShadow { Blur = 12, Color = Color.FromArgb(150, 255, 85, 0) }));
        using (context.PushClip(new RoundedRect(inside, inside.Height / 2)))
        {
            for (double x = 0; x < lit.Width - 1; x += TICK + GAP)
            {
                double at = x / inside.Width;
                Color color = Color.FromRgb(Mix(FROM.R, TO.R, at), Mix(FROM.G, TO.G, at), Mix(FROM.B, TO.B, at));
                context.DrawRectangle(new SolidColorBrush(color), null, new RoundedRect(new Rect(inside.X + x, inside.Y, Math.Min(TICK, lit.Width - x), inside.Height), 1));
            }
        }
    }

    private static byte Mix(byte a, byte b, double t) => (byte)(a + (b - a) * t);
}

/// <summary>The metal rim with warning stripes around the place to drop photos.</summary>
public sealed class DropFrame : Decorator
{
    public static readonly StyledProperty<bool> IsHotProperty = AvaloniaProperty.Register<DropFrame, bool>(nameof(IsHot));
    private const double RIM = 5, STRIPES = 9;
    private static readonly IBrush METAL = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#7C8593"), 0), new GradientStop(Color.Parse("#C5CBD3"), 0.35),
            new GradientStop(Color.Parse("#59616E"), 0.6), new GradientStop(Color.Parse("#A3ABB7"), 1),
        },
    };

    static DropFrame() => AffectsRender<DropFrame>(IsHotProperty);

    /// <summary>Photos are being dragged over it.</summary>
    public bool IsHot
    {
        get => GetValue(IsHotProperty);
        set => SetValue(IsHotProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Rect all = new Rect(Bounds.Size).Deflate(1);
        context.DrawRectangle(METAL, null, new RoundedRect(all, 12), new BoxShadows(new BoxShadow { Blur = 14, OffsetY = 4, Color = Color.FromArgb(120, 0, 0, 0) }));
        Rect inside = all.Deflate(RIM);
        context.DrawRectangle(new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse(IsHot ? "#3B2A20" : "#262C35"), 0), new GradientStop(Color.Parse(IsHot ? "#4A3020" : "#343B45"), 1) },
        }, new Pen(new SolidColorBrush(Color.Parse("#171B21"))), new RoundedRect(inside, 8));

        // Stripes along the edges, fading out towards the middle of the long sides.
        Rect band = inside.Deflate(4), hole = band.Deflate(STRIPES);
        CombinedGeometry edge = new(GeometryCombineMode.Exclude, new RectangleGeometry(band), new RectangleGeometry(hole));
        using (context.PushGeometryClip(edge))
        {
            for (double x = band.X - band.Height; x < band.Right; x += 18)
            {
                for (double y = band.Y; y < band.Bottom; y += STRIPES)
                {
                    y = y + 2 * STRIPES > band.Bottom ? band.Bottom - STRIPES : y; // the last row sits on the edge
                    bool side = y > band.Y && y + STRIPES < band.Bottom;
                    double left = x + band.Bottom - y;
                    if (side && left > band.X + 2 * STRIPES && left < band.Right - 3 * STRIPES)
                    {
                        continue;
                    }

                    double fromMiddle = Math.Abs(left - band.Center.X) / (band.Width / 2);
                    double strength = IsHot ? 1 : Math.Clamp((fromMiddle - 0.25) / 0.5, 0, 1);
                    StreamGeometry stripe = new();
                    using (StreamGeometryContext g = stripe.Open())
                    {
                        g.BeginFigure(new Point(left, y), true);
                        g.LineTo(new Point(left + 9, y));
                        g.LineTo(new Point(left + 9 - STRIPES, y + STRIPES));
                        g.LineTo(new Point(left - STRIPES, y + STRIPES));
                        g.EndFigure(true);
                    }

                    context.DrawGeometry(new SolidColorBrush(Color.FromArgb((byte)(strength * 130), 224, 112, 44)), null, stripe);
                }
            }
        }
    }
}

/// <summary>The machined plate behind the savings number, with orange light in its corners.</summary>
public sealed class HeroPlate : Decorator
{
    private static readonly IPen DARK = new Pen(new SolidColorBrush(Color.Parse("#14181D")), 1.5);
    private static readonly IPen RIM = new Pen(new SolidColorBrush(Color.Parse("#7E8794")));
    private static readonly IPen GLOW = new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 100, 0)), 7, lineCap: PenLineCap.Round);
    private static readonly IPen LIGHT = new Pen(new SolidColorBrush(Color.Parse("#FF7A2A")), 2.2, lineCap: PenLineCap.Round);

    public override void Render(DrawingContext context)
    {
        Rect all = new Rect(Bounds.Size).Deflate(0.5);
        context.DrawRectangle(Metal.Dark, RIM, new RoundedRect(all, 10), new BoxShadows(new BoxShadow { Blur = 16, OffsetY = 5, Color = Color.FromArgb(130, 0, 0, 0) }));
        using (context.PushClip(new RoundedRect(all, 10)))
        {
            context.DrawRectangle(Metal.Grain, null, all);
        }

        Rect r = all.Deflate(6);
        double run = Math.Min(100, r.Width / 4), drop = Math.Min(52, r.Height / 4);
        context.DrawRectangle(null, DARK, new RoundedRect(r.Deflate(2), 5));
        foreach (IPen pen in new[] { GLOW, LIGHT })
        {
            foreach ((double sx, double sy) in new[] { (1.0, 1.0), (-1.0, 1.0), (1.0, -1.0), (-1.0, -1.0) })
            {
                Point corner = new(sx > 0 ? r.X : r.Right, sy > 0 ? r.Y : r.Bottom);
                StreamGeometry line = new();
                using (StreamGeometryContext g = line.Open())
                {
                    g.BeginFigure(corner + new Vector(sx * run, 0), false);
                    g.LineTo(corner + new Vector(sx * 5, 0));
                    g.LineTo(corner + new Vector(0, sy * 5));
                    g.LineTo(corner + new Vector(0, sy * drop));
                    g.LineTo(corner + new Vector(sx * 3, sy * (drop + 5)));
                    g.LineTo(corner + new Vector(sx * 3, sy * r.Height / 2));
                    g.EndFigure(false);
                }

                context.DrawGeometry(null, pen, line);
            }
        }
    }
}

internal static class Metal
{
    public static readonly IBrush Dark = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#3A414B"), 0), new GradientStop(Color.Parse("#596069"), 0.45),
            new GradientStop(Color.Parse("#3C434D"), 0.75), new GradientStop(Color.Parse("#4A515B"), 1),
        },
    };

    public static readonly IBrush Grain = new ImageBrush(new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Blaze/Assets/brushed.png"))))
    {
        TileMode = TileMode.Tile, Stretch = Stretch.None, DestinationRect = new RelativeRect(0, 0, 1024, 256, RelativeUnit.Absolute), Opacity = 0.38,
    };
}

/// <summary>A border with the brushed grain on top of its colour. (Avalonia's own Border can't be drawn over.)</summary>
public sealed class BrushedBorder : Decorator
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty = Border.BackgroundProperty.AddOwner<BrushedBorder>();
    public static readonly StyledProperty<IBrush?> BorderBrushProperty = Border.BorderBrushProperty.AddOwner<BrushedBorder>();
    public static readonly StyledProperty<Thickness> BorderThicknessProperty = Border.BorderThicknessProperty.AddOwner<BrushedBorder>();
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner<BrushedBorder>();
    public static readonly StyledProperty<BoxShadows> BoxShadowProperty = Border.BoxShadowProperty.AddOwner<BrushedBorder>();

    static BrushedBorder() => AffectsRender<BrushedBorder>(BackgroundProperty, BorderBrushProperty, BorderThicknessProperty, CornerRadiusProperty, BoxShadowProperty);

    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }
    public IBrush? BorderBrush { get => GetValue(BorderBrushProperty); set => SetValue(BorderBrushProperty, value); }
    public Thickness BorderThickness { get => GetValue(BorderThicknessProperty); set => SetValue(BorderThicknessProperty, value); }
    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public BoxShadows BoxShadow { get => GetValue(BoxShadowProperty); set => SetValue(BoxShadowProperty, value); }

    public override void Render(DrawingContext context)
    {
        Rect all = new(Bounds.Size);
        double line = BorderThickness.Top;
        RoundedRect shape = new(all.Deflate(BorderThickness.IsUniform ? line / 2 : 0), CornerRadius);
        context.DrawRectangle(Background, null, shape, BoxShadow);
        using (context.PushClip(shape))
        {
            context.DrawRectangle(Metal.Grain, null, all);
        }

        if (line > 0 && BorderBrush != null)
        {
            if (BorderThickness.IsUniform)
            {
                context.DrawRectangle(null, new Pen(BorderBrush, line), shape);
            }
            else
            {
                context.DrawRectangle(BorderBrush, null, all.WithHeight(line));
            }
        }
    }
}
