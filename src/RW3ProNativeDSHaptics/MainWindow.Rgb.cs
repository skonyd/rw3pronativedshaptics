using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using RadioButton = System.Windows.Controls.RadioButton;

namespace RW3ProNativeDSHaptics;

/// <summary>
/// RGB page. The Wolverine V3 Pro has one light, the RAZER wordmark; the page shows the pad with that wordmark lit the
/// way the chosen effect will light it, and only the settings that effect uses. Every change goes to the pad at once
/// (class 0x0F, <see cref="WolverineLightingAndBattery.ApplyLighting"/>); the pad renders the effect itself, the demo here
/// only imitates it.
/// </summary>
public partial class MainWindow
{
    private PadArt? _rgbArt;
    private Color _rgbC1 = Color.FromRgb(0x00, 0xFF, 0x00), _rgbC2 = Color.FromRgb(0x00, 0xA2, 0xFF);
    private int _rgbSlot = 1;
    private ChromaEffect _lastNonOffRgbEffect = ChromaEffect.Spectrum;

    private readonly DispatcherTimer _rgbDemoTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Random _rgbRandom = new();
    private double _demoTime, _starLevel;
    private Color _starColor = Colors.White, _breathRandom = Colors.White;
    private long _rgbReactiveAt = long.MinValue / 2;
    private int _breathCycle = -1;

    private static readonly (string Hex, string Name)[] RgbPalette =
    [
        ("#00FF00", "Razer yeşili"), ("#00FFD5", "Turkuaz"), ("#00A2FF", "Mavi"), ("#0040FF", "Lacivert"), ("#A800FF", "Mor"),
        ("#FF2FD0", "Pembe"), ("#FF1E1E", "Kırmızı"), ("#FF6A00", "Turuncu"), ("#FFB800", "Sarı"), ("#FFFFFF", "Beyaz"),
    ];

    private static (byte R, byte G, byte B) ParseHexColor(string? hex, (byte R, byte G, byte B) fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            return (r, g, b);
        return fallback;
    }

    private static Color ToColor((byte R, byte G, byte B) c) => Color.FromRgb(c.R, c.G, c.B);
    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private void InitializeRgbUi()
    {
        _rgbUpdating = true;
        try
        {
            if (!Enum.IsDefined(_settings.RgbEffect)) _settings.RgbEffect = ChromaEffect.Spectrum;
            _rgbC1 = ToColor(ParseHexColor(_settings.RgbColor1Hex, (0, 255, 0)));
            _rgbC2 = ToColor(ParseHexColor(_settings.RgbColor2Hex, (0, 162, 255)));
            RgbBrightnessSlider.Value = Math.Clamp(_settings.RgbBrightnessPercent, 0, 100);
            (_settings.RgbBreathingMode switch { 0 => RgbModeRandom, 2 => RgbMode2Color, _ => RgbMode1Color }).IsChecked = true;
            (Math.Clamp(_settings.RgbSpeed, 1, 3) switch { 1 => RgbSpeed1, 3 => RgbSpeed3, _ => RgbSpeed2 }).IsChecked = true;
            RgbSaveToProfileCheck.IsChecked = _settings.RgbSaveToPad;
            if (_settings.RgbEffect != ChromaEffect.Off) _lastNonOffRgbEffect = _settings.RgbEffect;
            RgbPowerSwitch.IsChecked = _settings.RgbEffect != ChromaEffect.Off;
            EffectRadio(_lastNonOffRgbEffect).IsChecked = true;
            BuildRgbSwatches();
            UpdateRgbPreviewUi();
        }
        finally { _rgbUpdating = false; }
        InitRgbDemo();
        // direct mode: each time the pad (re)connects, RW3 puts the user's lighting back instead of its dim white
        WinUsbGipTransport.UserLighting = () =>
        {
            var (c1, c2) = (ParseHexColor(_settings.RgbColor1Hex, (0, 255, 0)), ParseHexColor(_settings.RgbColor2Hex, (0, 162, 255)));
            return WolverineLightingAndBattery.ApplyLighting(_settings.RgbEffect, _settings.RgbBrightnessPercent, c1, c2,
                _settings.RgbBreathingMode, _settings.RgbWaveDirection, _settings.RgbSpeed, 0).Ok;
        };
    }

    private RadioButton EffectRadio(ChromaEffect effect) => effect switch
    {
        ChromaEffect.Static => RgbEffStatic,
        ChromaEffect.Wave => RgbEffWave,
        ChromaEffect.Breathing => RgbEffBreathing,
        ChromaEffect.Reactive => RgbEffReactive,
        ChromaEffect.Starlight => RgbEffStarlight,
        _ => RgbEffSpectrum
    };

    private void BuildRgbSwatches()
    {
        if (RgbSwatchPanel.Children.Count > 0) return;
        var style = (Style)FindResource("Swatch");
        foreach (var (hex, name) in RgbPalette)
        {
            var rb = new RadioButton
            {
                Style = style, GroupName = "RgbSwatch", Tag = hex, ToolTip = name,
                Background = new SolidColorBrush(ToColor(ParseHexColor(hex, (0, 0, 0))))
            };
            System.Windows.Automation.AutomationProperties.SetName(rb, name);
            rb.Click += RgbSwatch_Click;
            RgbSwatchPanel.Children.Add(rb);
        }
    }

    private Color SlotColor => _rgbSlot == 2 ? _rgbC2 : _rgbC1;

    private static string EffectName(ChromaEffect e) => e switch
    {
        ChromaEffect.Static => "Sabit",
        ChromaEffect.Breathing => "Nefes",
        ChromaEffect.Spectrum => "Spektrum",
        ChromaEffect.Wave => "Dalga",
        ChromaEffect.Starlight => "Yıldız",
        ChromaEffect.Reactive => "Tepkili",
        _ => "Kapalı"
    };

    private static string EffectHint(ChromaEffect e) => e switch
    {
        ChromaEffect.Static => "Seçtiğin renk sürekli yanar.",
        ChromaEffect.Breathing => "Işık yavaşça yanıp söner.",
        ChromaEffect.Spectrum => "Bütün renkler arasında yavaşça döner.",
        ChromaEffect.Wave => "Renkler akar. Kolda tek ışık olduğu için Spektrum'a benzer görünür.",
        ChromaEffect.Starlight => "Rastgele anlarda kısa ışıltılar.",
        ChromaEffect.Reactive => "Bir tuşa basınca yanar, sonra söner. Soldaki kola tıklayarak dene.",
        _ => ""
    };

    /// <summary>Shows the settings the chosen effect uses and the current colours; no hardware traffic.</summary>
    private void UpdateRgbPreviewUi()
    {
        if (RgbSettingsPanel == null) return;
        var eff = _settings.RgbEffect;
        bool on = eff != ChromaEffect.Off;
        var shown = on ? eff : _lastNonOffRgbEffect;
        int mode = _settings.RgbBreathingMode;

        RgbSettingsPanel.IsEnabled = on;
        RgbSettingsPanel.Opacity = on ? 1 : 0.45;

        bool hasMode = shown is ChromaEffect.Breathing or ChromaEffect.Starlight;
        bool twoColors = hasMode && mode == 2;
        bool needsColor = shown is ChromaEffect.Static or ChromaEffect.Reactive || (hasMode && mode is 1 or 2);
        RgbColorModePanel.Visibility = hasMode ? Visibility.Visible : Visibility.Collapsed;
        RgbColorsPanel.Visibility = needsColor ? Visibility.Visible : Visibility.Collapsed;
        RgbSlotBox.Visibility = twoColors ? Visibility.Visible : Visibility.Collapsed;
        RgbSpeedPanel.Visibility = shown is ChromaEffect.Wave or ChromaEffect.Reactive or ChromaEffect.Starlight ? Visibility.Visible : Visibility.Collapsed;
        RgbColorTitle.Text = twoColors ? "Renk seç" : "Renk";
        RgbEffectHint.Text = EffectHint(shown);

        bool prev = _rgbUpdating;
        _rgbUpdating = true;
        try
        {
            if (!twoColors && _rgbSlot == 2) { _rgbSlot = 1; RgbSlot1.IsChecked = true; }
            var c = SlotColor;
            RgbRSlider.Value = c.R; RgbGSlider.Value = c.G; RgbBSlider.Value = c.B;
            string hex = Hex(c);
            foreach (var sw in RgbSwatchPanel.Children.OfType<RadioButton>())
                sw.IsChecked = string.Equals(sw.Tag as string, hex, StringComparison.OrdinalIgnoreCase);
        }
        finally { _rgbUpdating = prev; }
        RgbColor1Dot.Fill = new SolidColorBrush(_rgbC1);
        RgbColor2Dot.Fill = new SolidColorBrush(_rgbC2);

        string detail = hasMode ? (mode switch { 0 => " · rastgele renk", 2 => " · iki renk", _ => "" }) : "";
        RgbPreviewTitle.Text = on ? $"{EffectName(eff)}{detail} · parlaklık %{_settings.RgbBrightnessPercent}" : "Kapalı";
    }

    private void RgbPower_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating) return;
        if (RgbPowerSwitch.IsChecked == true)
            _settings.RgbEffect = _lastNonOffRgbEffect == ChromaEffect.Off ? ChromaEffect.Spectrum : _lastNonOffRgbEffect;
        else
        {
            if (_settings.RgbEffect != ChromaEffect.Off) _lastNonOffRgbEffect = _settings.RgbEffect;
            _settings.RgbEffect = ChromaEffect.Off;
        }
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    /// <summary>Shortcut: light on / off.</summary>
    private void ToggleRgbPower() => RgbPowerSwitch.IsChecked = RgbPowerSwitch.IsChecked != true;

    /// <summary>Shortcut: next effect (turns the light on if it was off).</summary>
    private void CycleRgbEffect()
    {
        ChromaEffect[] order = [ChromaEffect.Spectrum, ChromaEffect.Wave, ChromaEffect.Breathing, ChromaEffect.Starlight, ChromaEffect.Reactive, ChromaEffect.Static];
        var current = _settings.RgbEffect == ChromaEffect.Off ? _lastNonOffRgbEffect : _settings.RgbEffect;
        var next = order[(Array.IndexOf(order, current) + 1) % order.Length];
        EffectRadio(next).IsChecked = true;
        if (_settings.RgbEffect == ChromaEffect.Off) RgbPowerSwitch.IsChecked = true;
    }

    private void RgbEffect_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out ChromaEffect eff)) return;
        _lastNonOffRgbEffect = eff;
        _settings.RgbEffect = eff;
        _rgbUpdating = true;
        try { RgbPowerSwitch.IsChecked = true; }
        finally { _rgbUpdating = false; }
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void RgbOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating) return;
        _settings.RgbBreathingMode = RgbModeRandom.IsChecked == true ? 0 : RgbMode2Color.IsChecked == true ? 2 : 1;
        _settings.RgbSpeed = RgbSpeed1.IsChecked == true ? 1 : RgbSpeed3.IsChecked == true ? 3 : 2;
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void RgbSlot_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating) return;
        _rgbSlot = RgbSlot2.IsChecked == true ? 2 : 1;
        UpdateRgbPreviewUi();
    }

    private void SetSlotColor(Color c)
    {
        if (_rgbSlot == 2) _rgbC2 = c; else _rgbC1 = c;
    }

    private void RgbSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string hex }) return;
        SetSlotColor(ToColor(ParseHexColor(hex, (0, 255, 0))));
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void RgbSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _rgbUpdating) return;
        SetSlotColor(Color.FromRgb((byte)RgbRSlider.Value, (byte)RgbGSlider.Value, (byte)RgbBSlider.Value));
        ScheduleSaveAndApplyRgb(immediate: false);
    }

    private void RgbCustomToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = RgbCustomPanel.Visibility != Visibility.Visible;
        RgbCustomPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        RgbCustomToggle.Content = show ? "Özel rengi gizle" : "Özel renk…";
    }

    private void RgbBrightness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _rgbUpdating) return;
        _settings.RgbBrightnessPercent = (int)e.NewValue;
        ScheduleSaveAndApplyRgb(immediate: false);
    }

    private void RgbSaveToPad_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating) return;
        _settings.RgbSaveToPad = RgbSaveToProfileCheck.IsChecked == true;
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void ScheduleSaveAndApplyRgb(bool immediate)
    {
        _settings.RgbColor1Hex = Hex(_rgbC1);
        _settings.RgbColor2Hex = Hex(_rgbC2);
        UpdateRgbPreviewUi();

        if (immediate)
        {
            _rgbDebounceTimer?.Stop();
            SaveAndApplyRgbNow();
            return;
        }
        if (_rgbDebounceTimer == null)
        {
            _rgbDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            _rgbDebounceTimer.Tick += (_, _) =>
            {
                _rgbDebounceTimer.Stop();
                SaveAndApplyRgbNow();
            };
        }
        _rgbDebounceTimer.Stop();
        _rgbDebounceTimer.Start();
    }

    private void SaveAndApplyRgbNow()
    {
        var c1 = (_rgbC1.R, _rgbC1.G, _rgbC1.B);
        var c2 = (_rgbC2.R, _rgbC2.G, _rgbC2.B);
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("RGB ayar kaydı", ex); }

        byte profileSlot = _settings.RgbSaveToPad ? WolverineLightingAndBattery.AllProfiles : (byte)0;
        var eff = _settings.RgbEffect;
        int br = _settings.RgbBrightnessPercent;
        int bMode = _settings.RgbBreathingMode, wDir = _settings.RgbWaveDirection, spd = _settings.RgbSpeed;

        Task.Run(() =>
        {
            var (ok, msg) = WolverineLightingAndBattery.ApplyLighting(eff, br, c1, c2, bMode, wDir, spd, profileSlot);
            Dispatcher.BeginInvoke(() =>
            {
                RgbStatusText.Text = ok ? (profileSlot != 0 ? "✓ Kola gönderildi ve hafızasına kaydedildi." : "✓ Kola gönderildi.") : "⚠ " + msg;
                RgbStatusText.Foreground = ok ? MutedBrush : WarnBrush;
            });
        });
    }

    // ───────────────────────── live demo on the drawing ─────────────────────────

    private void InitRgbDemo()
    {
        if (_rgbArt != null || RgbPadHost == null) return;
        _rgbArt = PadArt.Front();
        RgbPadHost.Child = _rgbArt.Root;
        _rgbDemoTimer.Tick += RgbDemo_Tick;
        _rgbDemoTimer.Start();
    }

    /// <summary>Reactive: a click on the demo or a button on the pad lights it up.</summary>
    private void RgbDemo_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => _rgbReactiveAt = Environment.TickCount64;
    private void RgbDemoPadPressed() => _rgbReactiveAt = Environment.TickCount64;

    private static readonly Color UnlitWordmark = Color.FromRgb(0x4A, 0x50, 0x5A);

    private void RgbDemo_Tick(object? sender, EventArgs e)
    {
        if (_rgbArt?.Logo == null || RgbPage.Visibility != Visibility.Visible) return;
        double speed = Math.Clamp(_settings.RgbSpeed, 1, 3) switch { 1 => 0.5, 3 => 2.0, _ => 1.0 };
        _demoTime += 0.033;
        double bright = Math.Clamp(_settings.RgbBrightnessPercent, 0, 100) / 100.0;
        var c = Scale(DemoColor(_settings.RgbEffect, speed), bright);
        double level = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0;

        var shown = Color.FromRgb(Math.Max(UnlitWordmark.R, c.R), Math.Max(UnlitWordmark.G, c.G), Math.Max(UnlitWordmark.B, c.B));
        if (_rgbArt.Logo.Foreground is SolidColorBrush fg && !fg.IsFrozen) fg.Color = shown;
        else _rgbArt.Logo.Foreground = new SolidColorBrush(shown);
        if (_rgbArt.Logo.Effect is DropShadowEffect glow) { glow.Color = c; glow.Opacity = level; }
        if (_rgbArt.LogoHalo?.Fill is RadialGradientBrush halo && !halo.IsFrozen && halo.GradientStops.Count > 0)
            halo.GradientStops[0].Color = Color.FromArgb((byte)(0x80 * level), c.R, c.G, c.B);
    }

    private Color DemoColor(ChromaEffect effect, double speed)
    {
        switch (effect)
        {
            case ChromaEffect.Off: return Colors.Black;
            case ChromaEffect.Static: return _rgbC1;
            case ChromaEffect.Spectrum: return Hue(_demoTime * 0.12 * speed);
            case ChromaEffect.Wave: return Hue(_demoTime * 0.25 * speed);
            case ChromaEffect.Breathing:
            {
                double phase = _demoTime / 4.0;
                int cycle = (int)Math.Floor(phase);
                if (cycle != _breathCycle) { _breathCycle = cycle; _breathRandom = Hue(_rgbRandom.NextDouble()); }
                double level = Math.Pow(Math.Sin(Math.PI * (phase - cycle)), 2);
                var baseColor = _settings.RgbBreathingMode switch { 0 => _breathRandom, 2 => cycle % 2 == 0 ? _rgbC1 : _rgbC2, _ => _rgbC1 };
                return Scale(baseColor, level);
            }
            case ChromaEffect.Reactive:
            {
                double age = (Environment.TickCount64 - _rgbReactiveAt) / 1000.0;
                double level = age < 0 ? 0 : Math.Max(0, 1 - age / (0.9 / speed));
                return Scale(_rgbC1, level);
            }
            case ChromaEffect.Starlight:
            {
                if (_starLevel <= 0.02 && _rgbRandom.NextDouble() < 0.03 * speed)
                {
                    _starLevel = 1;
                    _starColor = _settings.RgbBreathingMode switch { 0 => Hue(_rgbRandom.NextDouble()), 2 => _rgbRandom.Next(2) == 0 ? _rgbC1 : _rgbC2, _ => _rgbC1 };
                }
                _starLevel = Math.Max(0, _starLevel - 0.03 * speed);
                return Scale(_starColor, _starLevel);
            }
            default: return _rgbC1;
        }
    }

    private static Color Scale(Color c, double k) => Color.FromRgb((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));

    private static Color Hue(double h)
    {
        h -= Math.Floor(h);
        double r = Math.Clamp(Math.Abs(h * 6 - 3) - 1, 0, 1), g = Math.Clamp(2 - Math.Abs(h * 6 - 2), 0, 1), b = Math.Clamp(2 - Math.Abs(h * 6 - 4), 0, 1);
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }
}
