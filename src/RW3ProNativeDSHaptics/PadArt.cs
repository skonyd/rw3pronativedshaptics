using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Brush = System.Windows.Media.Brush;
using Rectangle = System.Windows.Shapes.Rectangle;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace RW3ProNativeDSHaptics;

/// <summary>
/// The Wolverine V3 Pro drawn to the proportions of Razer's product photos (black model). Front: sticks, ABXY, D-pad and
/// the pad's one light, the RAZER wordmark between View and Menu. Back, seen as held (left grip on the left): triggers,
/// bumpers, the claw bumpers M1/M2 and the four paddles M3–M6, with callouts that say what each one does. Vector, so the
/// RGB page can light the wordmark and the Keys page can highlight a paddle.
/// </summary>
public sealed class PadArt
{
    public const double Width = 440, Height = 300;

    /// <summary>The body outline; the grips end at the bottom, the top edge is the bumper line.</summary>
    private const string BodyData =
        "M 220,22 C 290,20 330,22 352,30 C 385,40 400,58 406,80 C 414,120 420,170 418,210 C 416,250 404,278 378,280 " +
        "C 352,282 338,262 322,236 C 306,214 282,208 220,208 C 158,208 134,214 118,236 C 102,262 88,282 62,280 " +
        "C 36,278 24,250 22,210 C 20,170 26,120 34,80 C 40,58 55,40 88,30 C 110,22 150,20 220,22 Z";

    public Canvas Root { get; }

    /// <summary>Front only: the lit wordmark and the glow around it.</summary>
    public TextBlock? Logo { get; private set; }
    public Ellipse? LogoHalo { get; private set; }

    /// <summary>Back only: each M button's shape, where its callout line ends, and its callout.</summary>
    public Dictionary<MButtonId, Shape> MButtons { get; } = new();
    public Dictionary<MButtonId, Callout> Callouts { get; } = new();

    public sealed record Callout(Border Box, TextBlock Value, TextBlock Name);

    private PadArt(Canvas root) => Root = root;

    // ── palette (black model, studio light from above) ──
    private static readonly Color BodyTop = Color.FromRgb(0x34, 0x38, 0x40), BodyBottom = Color.FromRgb(0x18, 0x1A, 0x1F);
    private static readonly SolidColorBrush Edge = Frozen(0x4A, 0x50, 0x5A), Glyph = Frozen(0xD5, 0xDA, 0xE2),
        Well = Frozen(0x0D, 0x0E, 0x11), Plastic = Frozen(0x2A, 0x2E, 0x35), PlasticEdge = Frozen(0x44, 0x4A, 0x54),
        Dim = Frozen(0x5A, 0x60, 0x6A);

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Brush Radial(Color center, Color edge, double ox = 0.4, double oy = 0.35) =>
        new RadialGradientBrush(center, edge) { GradientOrigin = new Point(ox, oy), Center = new Point(0.5, 0.5) };

    private static Path P(string data, Brush? fill, Brush? stroke = null, double th = 1.2) =>
        new() { Data = Geometry.Parse(data), Fill = fill, Stroke = stroke, StrokeThickness = th };

    private static T At<T>(Canvas c, T e, double x, double y) where T : UIElement
    {
        Canvas.SetLeft(e, x); Canvas.SetTop(e, y);
        c.Children.Add(e);
        return e;
    }

    private static Ellipse Circle(Canvas c, double cx, double cy, double r, Brush? fill, Brush? stroke = null, double th = 1.2) =>
        At(c, new Ellipse { Width = 2 * r, Height = 2 * r, Fill = fill, Stroke = stroke, StrokeThickness = th }, cx - r, cy - r);

    private static TextBlock Label(Canvas c, string text, double cx, double cy, double size, Brush fg, bool bold = true, double w = 60, double h = 20)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, Foreground = fg, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        At(c, new Grid { Width = w, Height = h, Children = { t }, IsHitTestVisible = false }, cx - w / 2, cy - h / 2);
        return t;
    }

    private static Path Mirror(Path p)
    {
        p.RenderTransform = new ScaleTransform(-1, 1, Width / 2, 0);
        return p;
    }

    private static void Shadow(Canvas c)
    {
        var g = new RadialGradientBrush(Color.FromArgb(0x90, 0, 0, 0), Color.FromArgb(0, 0, 0, 0));
        At(c, new Ellipse { Width = 340, Height = 26, Fill = g }, 50, 272);
    }

    private static void Body(Canvas c)
    {
        c.Children.Add(P(BodyData, new LinearGradientBrush(BodyTop, BodyBottom, 90), Edge, 1.3));
        // soft studio sheen across the top
        var sheen = new RadialGradientBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF), Color.FromArgb(0, 0xFF, 0xFF, 0xFF))
        { Center = new Point(0.5, 0.12), GradientOrigin = new Point(0.5, 0.05), RadiusX = 0.6, RadiusY = 0.45 };
        c.Children.Add(P(BodyData, sheen));
    }

    // ───────────────────────── front ─────────────────────────

    public static PadArt Front()
    {
        var c = new Canvas { Width = Width, Height = Height, ClipToBounds = false };
        var art = new PadArt(c);
        Shadow(c);

        // bumpers peek over the top edge
        const string lb = "M 74,40 C 82,24 104,16 140,15 C 158,15 168,18 172,24 L 174,32 C 140,28 104,32 74,40 Z";
        c.Children.Add(P(lb, Plastic, PlasticEdge));
        c.Children.Add(Mirror(P(lb, Plastic, PlasticEdge)));
        Body(c);

        // Xbox button
        Circle(c, 220, 44, 14, Radial(Color.FromRgb(0x44, 0x49, 0x52), Color.FromRgb(0x1C, 0x1E, 0x22)), Frozen(0x60, 0x66, 0x70));
        c.Children.Add(new Path
        {
            Data = Geometry.Parse("M 215.5,39 C 218,41.5 222,46.5 224.5,49 M 224.5,39 C 222,41.5 218,46.5 215.5,49"),
            Stroke = Glyph, StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });

        // the light: RAZER wordmark (and the glow it throws on the shell)
        art.LogoHalo = At(c, new Ellipse
        {
            Width = 120, Height = 38, IsHitTestVisible = false,
            Fill = new RadialGradientBrush(Color.FromArgb(0x70, 0x00, 0xFF, 0x00), Color.FromArgb(0, 0x00, 0xFF, 0x00))
        }, 160, 59);
        art.Logo = Label(c, "R A Z E R", 220, 78, 9.5, new SolidColorBrush(Color.FromRgb(0x00, 0xFF, 0x00)), true, 70, 16);
        art.Logo.Effect = new DropShadowEffect { BlurRadius = 9, ShadowDepth = 0, Opacity = 1, Color = Color.FromRgb(0x00, 0xFF, 0x00) };

        // View / Menu
        Circle(c, 178, 78, 7, Well, Dim, 1);
        Label(c, "⧉", 178, 78, 7, Glyph, false, 14, 14);
        Circle(c, 262, 78, 7, Well, Dim, 1);
        Label(c, "≡", 262, 77.5, 9, Glyph, false, 14, 14);

        // sticks
        Stick(c, 111, 101);
        Stick(c, 279, 162);

        // ABXY
        FaceButton(c, 329, 75, "Y");
        FaceButton(c, 303, 101, "X");
        FaceButton(c, 355, 101, "B");
        FaceButton(c, 329, 127, "A");

        // D-pad
        Circle(c, 160, 162, 31, Well, Frozen(0x30, 0x34, 0x3C), 1);
        var cross = new CombinedGeometry(GeometryCombineMode.Union,
            new RectangleGeometry(new Rect(160 - 26, 162 - 8.5, 52, 17), 4, 4),
            new RectangleGeometry(new Rect(160 - 8.5, 162 - 26, 17, 52), 4, 4));
        c.Children.Add(new Path { Data = cross, Fill = Radial(Color.FromRgb(0x36, 0x3A, 0x42), Color.FromRgb(0x20, 0x23, 0x29), 0.45, 0.4), Stroke = PlasticEdge, StrokeThickness = 1 });
        Circle(c, 160, 162, 4.5, Frozen(0x1A, 0x1C, 0x20));

        // Share and the small round button below it
        At(c, new Rectangle { Width = 16, Height = 9, RadiusX = 4.5, RadiusY = 4.5, Fill = Well, Stroke = Dim, StrokeThickness = 1 }, 212, 135.5);
        Circle(c, 220, 160, 6, Well, Dim, 1);
        return art;
    }

    private static void Stick(Canvas c, double cx, double cy)
    {
        Circle(c, cx, cy, 30, Well, Frozen(0x3A, 0x3F, 0x48));
        Circle(c, cx, cy, 23, Radial(Color.FromRgb(0x46, 0x4B, 0x54), Color.FromRgb(0x1B, 0x1D, 0x22)), Frozen(0x2C, 0x30, 0x37));
        Circle(c, cx, cy, 15, null, Frozen(0x24, 0x27, 0x2E), 1.6);
    }

    private static void FaceButton(Canvas c, double cx, double cy, string letter)
    {
        Circle(c, cx, cy, 12.5, Radial(Color.FromRgb(0x3A, 0x3E, 0x47), Color.FromRgb(0x16, 0x18, 0x1C)), Frozen(0x4C, 0x52, 0x5C));
        Label(c, letter, cx, cy, 11, Glyph, true, 20, 20);
    }

    // ───────────────────────── back ─────────────────────────

    /// <summary>Canvas size of <see cref="BackWithCallouts"/>: the pad in the middle, callouts on both sides.</summary>
    public const double CalloutWidth = 732, CalloutHeight = 318;
    private const double PadX = 146, PadY = 10, BoxW = 150, BoxH = 60;

    private static readonly Dictionary<MButtonId, (Point Anchor, double BoxY, bool Left, string Name)> MLayout = new()
    {
        [MButtonId.M1] = (new Point(183, 30), 4, true, "M1 · sol pençe"),
        [MButtonId.M3] = (new Point(128, 168), 124, true, "M3 · sol üst pedal"),
        [MButtonId.M5] = (new Point(112, 214), 222, true, "M5 · sol alt pedal"),
        [MButtonId.M2] = (new Point(257, 30), 4, false, "M2 · sağ pençe"),
        [MButtonId.M4] = (new Point(312, 168), 124, false, "M4 · sağ üst pedal"),
        [MButtonId.M6] = (new Point(328, 214), 222, false, "M6 · sağ alt pedal"),
    };

    public static string MName(MButtonId id) => MLayout.TryGetValue(id, out var m) ? m.Name : id.ToString();

    public static PadArt Back()
    {
        var c = new Canvas { Width = Width, Height = Height };
        var art = new PadArt(c);
        Shadow(c);

        // triggers behind, then bumpers
        const string lt = "M 80,50 C 80,26 94,6 124,4 C 146,3 160,10 162,22 L 162,48 Z";
        c.Children.Add(P(lt, new LinearGradientBrush(Color.FromRgb(0x2E, 0x32, 0x39), Color.FromRgb(0x1A, 0x1C, 0x21), 90), PlasticEdge));
        c.Children.Add(Mirror(P(lt, new LinearGradientBrush(Color.FromRgb(0x2E, 0x32, 0x39), Color.FromRgb(0x1A, 0x1C, 0x21), 90), PlasticEdge)));
        const string lb = "M 58,60 C 62,40 82,28 120,24 L 162,24 L 164,40 C 120,40 86,46 58,60 Z";
        c.Children.Add(P(lb, Plastic, PlasticEdge));
        c.Children.Add(Mirror(P(lb, Plastic, PlasticEdge)));
        Label(c, "LT", 121, 16, 9, Dim, true, 30, 14);
        Label(c, "RT", 319, 16, 9, Dim, true, 30, 14);

        Body(c);

        // rubber grip texture, clipped to the shell
        var dots = new DrawingBrush(new GeometryDrawing(Frozen(0x0E, 0x10, 0x13), null, new EllipseGeometry(new Point(2, 2), 0.9, 0.9)))
        { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 4, 4), ViewportUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 4, 4), ViewboxUnits = BrushMappingMode.Absolute };
        At(c, new Rectangle { Width = Width, Height = Height, Fill = dots, Opacity = 0.55, Clip = Geometry.Parse(BodyData), IsHitTestVisible = false }, 0, 0);

        // the smooth back panel with the two trigger-stop switches
        At(c, new Rectangle { Width = 130, Height = 72, RadiusX = 18, RadiusY = 18, Fill = new LinearGradientBrush(Color.FromRgb(0x24, 0x27, 0x2D), Color.FromRgb(0x1A, 0x1C, 0x21), 90), Stroke = Frozen(0x33, 0x37, 0x3F), StrokeThickness = 1 }, 155, 44);
        Label(c, "WOLVERINE V3 PRO", 220, 58, 6.5, Frozen(0x55, 0x5B, 0x65), true, 120, 12);
        At(c, new Rectangle { Width = 18, Height = 8, RadiusX = 4, RadiusY = 4, Fill = Well, Stroke = Dim, StrokeThickness = 1 }, 166, 72);
        At(c, new Rectangle { Width = 18, Height = 8, RadiusX = 4, RadiusY = 4, Fill = Well, Stroke = Dim, StrokeThickness = 1 }, 256, 72);

        // M1 / M2: claw bumpers inside LB / RB
        art.MButtons[MButtonId.M1] = At(c, new Rectangle { Width = 36, Height = 15, RadiusX = 7, RadiusY = 7 }, 165, 23);
        art.MButtons[MButtonId.M2] = At(c, new Rectangle { Width = 36, Height = 15, RadiusX = 7, RadiusY = 7 }, 239, 23);

        // M3–M6: two paddles on each grip, along the middle fingers
        Paddle(art, MButtonId.M3, 128, 168, -28);
        Paddle(art, MButtonId.M5, 112, 214, -28);
        Paddle(art, MButtonId.M4, 312, 168, 28);
        Paddle(art, MButtonId.M6, 328, 214, 28);

        foreach (var (id, shape) in art.MButtons)
        {
            shape.Cursor = System.Windows.Input.Cursors.Hand;
            var p = MLayout[id].Anchor;
            Label(c, id.ToString(), p.X, p.Y, 9.5, Glyph, true, 30, 14);
        }
        art.SetSelected(null);
        return art;
    }

    private static void Paddle(PadArt art, MButtonId id, double cx, double cy, double angle)
    {
        var r = new Rectangle { Width = 22, Height = 46, RadiusX = 11, RadiusY = 11, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(angle) };
        art.MButtons[id] = At(art.Root, r, cx - 11, cy - 23);
    }

    /// <summary>The back with a callout per M button (name and function), for the Keys page.</summary>
    public static PadArt BackWithCallouts()
    {
        var pad = Back();
        var c = new Canvas { Width = CalloutWidth, Height = CalloutHeight };
        var art = new PadArt(c);
        var line = Frozen(0x3A, 0x4A, 0x6A);
        foreach (var (id, (anchor, boxY, left, name)) in MLayout)
        {
            double ax = anchor.X + PadX, ay = anchor.Y + PadY, by = boxY + BoxH / 2;
            double sx = left ? BoxW : CalloutWidth - BoxW, mx = left ? Math.Max(sx, ax - 26) : Math.Min(sx, ax + 26);
            c.Children.Add(new Polyline { Points = new PointCollection { new(sx, by), new(mx, by), new(ax, ay) }, Stroke = line, StrokeThickness = 1.2, IsHitTestVisible = false });
        }
        At(c, pad.Root, PadX, PadY);
        foreach (var (id, s) in pad.MButtons) art.MButtons[id] = s;
        // the pad's own M labels sit on top of the shapes; callout dots on top of everything
        foreach (var (id, (anchor, boxY, left, name)) in MLayout)
        {
            var nameText = new TextBlock { Text = name, FontSize = 13, Foreground = Frozen(0x93, 0xA2, 0xBF) };
            var value = new TextBlock { Text = "—", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Frozen(0xEE, 0xF3, 0xFF), TextTrimming = TextTrimming.CharacterEllipsis };
            var box = new Border
            {
                Width = BoxW, Height = BoxH, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 7, 10, 7),
                Cursor = System.Windows.Input.Cursors.Hand, Tag = id.ToString(),
                Child = new StackPanel { Children = { nameText, value } }
            };
            art.Callouts[id] = new Callout(box, value, nameText);
            At(c, box, left ? 0 : CalloutWidth - BoxW, boxY);
        }
        art.SetSelected(null);
        return art;
    }

    // ── selection look ──
    private static readonly Brush PaddleFill = new LinearGradientBrush(Color.FromRgb(0x44, 0x49, 0x52), Color.FromRgb(0x2A, 0x2E, 0x34), 90);
    private static readonly Brush PaddleSel = new LinearGradientBrush(Color.FromRgb(0x5A, 0x92, 0xFF), Color.FromRgb(0x2D, 0x62, 0xE0), 90);
    private static readonly SolidColorBrush PaddleEdge = Frozen(0x6A, 0x72, 0x80), PaddleSelEdge = Frozen(0xC6, 0xD8, 0xFF),
        BoxBg = Frozen(0x0F, 0x18, 0x29), BoxEdge = Frozen(0x22, 0x30, 0x4D), BoxSelBg = Frozen(0x17, 0x24, 0x43), Accent = Frozen(0x3D, 0x7B, 0xFF);

    /// <summary>Highlights one M button (shape and callout), or none.</summary>
    public void SetSelected(MButtonId? selected)
    {
        foreach (var (id, s) in MButtons)
        {
            bool on = id == selected;
            s.Fill = on ? PaddleSel : PaddleFill;
            s.Stroke = on ? PaddleSelEdge : PaddleEdge;
            s.StrokeThickness = on ? 1.6 : 1.2;
            s.Effect = on ? new DropShadowEffect { BlurRadius = 16, ShadowDepth = 0, Opacity = 0.9, Color = Color.FromRgb(0x3D, 0x7B, 0xFF) } : null;
        }
        foreach (var (id, co) in Callouts)
        {
            bool on = id == selected;
            co.Box.Background = on ? BoxSelBg : BoxBg;
            co.Box.BorderBrush = on ? Accent : BoxEdge;
            co.Box.BorderThickness = new Thickness(on ? 2 : 1);
        }
    }
}
