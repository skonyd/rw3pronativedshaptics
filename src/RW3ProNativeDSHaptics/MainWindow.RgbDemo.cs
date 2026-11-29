using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace RW3ProNativeDSHaptics;

/// <summary>RGB page: an animated demo of the chosen effect on a drawn Wolverine (what the pad will show), and one-click
/// themes. The pad renders the effects itself; this only imitates them so the choice can be seen before and without the
/// pad. Speed 1..3 maps to slow / medium / fast here as on the page's labels.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _rgbDemoTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Ellipse> _rgbLeds = new();
    private readonly Random _rgbRandom = new();
    private double[] _starLevel = Array.Empty<double>();
    private Color[] _starColor = Array.Empty<Color>();
    private double _demoTime;
    private long _rgbReactiveAt = long.MinValue / 2;
    private int _breathCycle = -1;
    private Color _breathRandom = Colors.White;

    private static readonly Point[] DemoLedPositions =
    [
        // across the top, between the bumpers
        new(96, 26), new(115, 24), new(134, 23), new(153, 22), new(167, 22), new(186, 23), new(205, 24), new(224, 26),
        // left grip
        new(44, 64), new(40, 88), new(42, 112), new(54, 132),
        // right grip
        new(276, 64), new(280, 88), new(278, 112), new(266, 132),
    ];

    private void InitRgbDemo()
    {
        if (RgbDemoCanvas == null || _rgbLeds.Count > 0) return;
        foreach (var p in DemoLedPositions)
        {
            var led = new Ellipse
            {
                Width = 9, Height = 9, Fill = new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x2A)),
                Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 0, Opacity = 0.9, Color = Colors.Black }
            };
            Canvas.SetLeft(led, p.X - 4.5); Canvas.SetTop(led, p.Y - 4.5);
            RgbDemoCanvas.Children.Add(led);
            _rgbLeds.Add(led);
        }
        _starLevel = new double[_rgbLeds.Count + 1];
        _starColor = new Color[_rgbLeds.Count + 1];
        RgbPreviewGlow.Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 0, Opacity = 0.9, Color = Colors.Black };
        _rgbDemoTimer.Tick += RgbDemo_Tick;
        _rgbDemoTimer.Start();
    }

    /// <summary>Reactive: a click on the demo or a button on the pad lights it up.</summary>
    private void RgbDemo_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => _rgbReactiveAt = Environment.TickCount64;
    private void RgbDemoPadPressed() => _rgbReactiveAt = Environment.TickCount64;

    private void RgbDemo_Tick(object? sender, EventArgs e)
    {
        if (RgbPage == null || RgbPage.Visibility != Visibility.Visible || _rgbLeds.Count == 0) return;
        double speed = Math.Clamp(_settings.RgbSpeed, 1, 3) switch { 1 => 0.5, 3 => 2.0, _ => 1.0 };
        _demoTime += 0.033;
        double bright = Math.Clamp(_settings.RgbBrightnessPercent, 0, 100) / 100.0;
        var c1 = ToColor(ParseHexColor(_settings.RgbColor1Hex, (0, 255, 0)));
        var c2 = ToColor(ParseHexColor(_settings.RgbColor2Hex, (0, 162, 255)));
        int n = _rgbLeds.Count;
        for (int i = 0; i <= n; i++)
        {
            // i == n is the logo in the middle
            double pos = i < n ? (DemoLedPositions[i].X - 40) / 240.0 : 0.5;
            Color c = DemoColor(_settings.RgbEffect, i, pos, speed, c1, c2);
            c = Scale(c, bright);
            if (i < n) Paint(_rgbLeds[i], c); else Paint(RgbPreviewGlow, c);
        }
    }

    private Color DemoColor(ChromaEffect effect, int i, double pos, double speed, Color c1, Color c2)
    {
        switch (effect)
        {
            case ChromaEffect.Off: return Colors.Black;
            case ChromaEffect.Static: return c1;
            case ChromaEffect.Spectrum: return Hue(_demoTime * 0.12 * speed);
            case ChromaEffect.Wave:
            {
                double dir = _settings.RgbWaveDirection == 2 ? 1 : -1;
                return Hue(_demoTime * 0.25 * speed + dir * pos);
            }
            case ChromaEffect.Breathing:
            {
                double period = 4.0;
                double phase = _demoTime / period;
                int cycle = (int)Math.Floor(phase);
                if (cycle != _breathCycle) { _breathCycle = cycle; _breathRandom = Hue(_rgbRandom.NextDouble()); }
                double level = Math.Pow(Math.Sin(Math.PI * (phase - cycle)), 2);
                Color baseColor = _settings.RgbBreathingMode switch { 0 => _breathRandom, 2 => cycle % 2 == 0 ? c1 : c2, _ => c1 };
                return Scale(baseColor, level);
            }
            case ChromaEffect.Reactive:
            {
                double age = (Environment.TickCount64 - _rgbReactiveAt) / 1000.0;
                double fade = 0.9 / speed;
                double level = age < 0 ? 0 : Math.Max(0, 1 - age / fade);
                return Scale(c1, level);
            }
            case ChromaEffect.Starlight:
            {
                if (_starLevel[i] <= 0.02 && _rgbRandom.NextDouble() < 0.012 * speed)
                {
                    _starLevel[i] = 1;
                    _starColor[i] = _settings.RgbBreathingMode switch { 0 => Hue(_rgbRandom.NextDouble()), 2 => _rgbRandom.Next(2) == 0 ? c1 : c2, _ => c1 };
                }
                _starLevel[i] = Math.Max(0, _starLevel[i] - 0.025 * speed);
                return Scale(_starColor[i], _starLevel[i]);
            }
            default: return c1;
        }
    }

    private static void Paint(Shape s, Color c)
    {
        var dim = Color.FromRgb(0x10, 0x18, 0x2A);
        var shown = Blend(dim, c);
        if (s.Fill is SolidColorBrush b && !b.IsFrozen) b.Color = shown; else s.Fill = new SolidColorBrush(shown);
        if (s.Effect is DropShadowEffect fx) fx.Color = c;
    }

    private static void Paint(Border b, Color c)
    {
        var shown = Blend(Color.FromRgb(0x10, 0x18, 0x2A), c);
        if (b.Background is SolidColorBrush br && !br.IsFrozen) br.Color = shown; else b.Background = new SolidColorBrush(shown);
        b.Opacity = 1;
        if (b.Effect is DropShadowEffect fx) fx.Color = c;
    }

    /// <summary>A lit LED over the dark body: black stays the body colour.</summary>
    private static Color Blend(Color dark, Color light) => Color.FromRgb(
        (byte)Math.Max(dark.R, light.R), (byte)Math.Max(dark.G, light.G), (byte)Math.Max(dark.B, light.B));

    private static Color ToColor((byte R, byte G, byte B) c) => Color.FromRgb(c.R, c.G, c.B);
    private static Color Scale(Color c, double k) => Color.FromRgb((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));

    private static Color Hue(double h)
    {
        h -= Math.Floor(h);
        double r = Math.Clamp(Math.Abs(h * 6 - 3) - 1, 0, 1), g = Math.Clamp(2 - Math.Abs(h * 6 - 2), 0, 1), b = Math.Clamp(2 - Math.Abs(h * 6 - 4), 0, 1);
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    // ── one-click themes ──
    private void RgbTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id }) return;
        (ChromaEffect eff, string c1, string c2, int mode, int speed, int bright) theme = id switch
        {
            "razer" => (ChromaEffect.Static, "#00FF00", "#00A2FF", 1, 2, 100),
            "rainbow" => (ChromaEffect.Wave, "#00FF00", "#00A2FF", 1, 2, 100),
            "ocean" => (ChromaEffect.Breathing, "#0040FF", "#00FFD5", 2, 2, 100),
            "fire" => (ChromaEffect.Starlight, "#FF1E1E", "#FF6A00", 2, 3, 100),
            "night" => (ChromaEffect.Starlight, "#A800FF", "#0040FF", 2, 1, 80),
            "reactive" => (ChromaEffect.Reactive, "#FFFFFF", "#00A2FF", 1, 2, 100),
            "playstation" => (ChromaEffect.Static, "#0040FF", "#00A2FF", 1, 2, 100),
            "dimwhite" => (ChromaEffect.Static, "#FFFFFF", "#FFFFFF", 1, 2, 15),
            _ => (_settings.RgbEffect, _settings.RgbColor1Hex ?? "#00FF00", _settings.RgbColor2Hex ?? "#00A2FF", _settings.RgbBreathingMode, _settings.RgbSpeed, _settings.RgbBrightnessPercent)
        };
        _rgbUpdating = true;
        try
        {
            _settings.RgbEffect = theme.eff;
            _settings.RgbBreathingMode = theme.mode;
            _settings.RgbSpeed = theme.speed;
            _settings.RgbBrightnessPercent = theme.bright;
            var (r1, g1, b1) = ParseHexColor(theme.c1, (0, 255, 0));
            var (r2, g2, b2) = ParseHexColor(theme.c2, (0, 162, 255));
            RgbR1Slider.Value = r1; RgbG1Slider.Value = g1; RgbB1Slider.Value = b1;
            RgbR2Slider.Value = r2; RgbG2Slider.Value = g2; RgbB2Slider.Value = b2;
            RgbBrightnessSlider.Value = theme.bright;
            (theme.mode switch { 0 => RgbModeRandom, 2 => RgbMode2Color, _ => RgbMode1Color }).IsChecked = true;
            (theme.speed switch { 1 => RgbSpeed1, 3 => RgbSpeed3, _ => RgbSpeed2 }).IsChecked = true;
            EffectRadio(theme.eff).IsChecked = true;
        }
        finally { _rgbUpdating = false; }
        ScheduleSaveAndApplyRgb(immediate: true);
    }
}
