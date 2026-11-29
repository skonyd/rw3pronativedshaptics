using System;
using System.Collections.Generic;
using System.Linq;

namespace RW3ProNativeDSHaptics;

public enum ShortcutTriggerKind
{
    ControllerCombo = 0,
    KeyboardHotkey = 1
}

public enum ShortcutAction
{
    CycleOutput = 0,
    OutputPhysical = 1,
    OutputXbox360 = 2,
    OutputXboxSeries = 3,
    OutputDualShock4 = 4,
    OutputDualSense = 5,
    TogglePalmAudio = 6,
    ToggleMelody = 7,
    CycleOutputLevel = 8,
    ToggleRgbPower = 9,
    CycleRgbEffect = 10,
    ToggleWindowVisibility = 11,
    VibrationLevelUp = 12,
    VibrationLevelDown = 13,
    RgbBrightnessUp = 14,
    RgbBrightnessDown = 15,
    SwitchToXboxMode = 16
}

public sealed class UserShortcut
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public ShortcutTriggerKind Kind { get; set; } = ShortcutTriggerKind.ControllerCombo;
    /// <summary>XInput button bitmask (e.g. ButtonView | ButtonDpadUp) when <see cref="Kind"/> is <see cref="ShortcutTriggerKind.ControllerCombo"/>.</summary>
    public ushort ControllerButtons { get; set; }
    /// <summary>Minimum hold duration in milliseconds for controller combos (0 = instant on press, e.g. 600 = hold 0.6s).</summary>
    public int HoldMs { get; set; }
    /// <summary>Win32 modifier flags (1=Alt, 2=Ctrl, 4=Shift, 8=Win) when <see cref="Kind"/> is <see cref="ShortcutTriggerKind.KeyboardHotkey"/>.</summary>
    public int KeyModifiers { get; set; }
    /// <summary>Virtual-Key code (VK_*) when <see cref="Kind"/> is <see cref="ShortcutTriggerKind.KeyboardHotkey"/>.</summary>
    public int VirtualKey { get; set; }
    public ShortcutAction Action { get; set; } = ShortcutAction.CycleOutput;
    public bool Enabled { get; set; } = true;

    public string TriggerDisplay => Kind == ShortcutTriggerKind.ControllerCombo
        ? ShortcutManager.FormatControllerCombo(ControllerButtons, HoldMs)
        : ShortcutManager.FormatKeyboardHotkey(KeyModifiers, VirtualKey);

    public string ActionDisplay => ShortcutManager.ActionLabel(Action);
    public string KindBadge => Kind == ShortcutTriggerKind.ControllerCombo ? "🎮 Kumanda" : "⌨ Klavye";
}

public sealed record BuiltInShortcutInfo(string Category, string Combo, string Description, string? RelatedTemplate = null);

/// <summary>A one-click RW3 shortcut (Keys tab, "Hızlı ekle"): ⧉ View + one button, held 1 s.</summary>
public sealed record ShortcutTemplate(string Key, ShortcutAction Action, ushort Buttons);

/// <summary>
/// Manages built-in shortcut reference information, custom user shortcuts (controller button combos + global keyboard hotkeys),
/// combo formatting, validation, and runtime edge/hold detection.
/// </summary>
public static class ShortcutManager
{
    public const int ModAlt = 0x0001;
    public const int ModControl = 0x0002;
    public const int ModShift = 0x0004;
    public const int ModWin = 0x0008;

    public const ushort ButtonDpadUp = 0x0001, ButtonDpadDown = 0x0002, ButtonDpadLeft = 0x0004, ButtonDpadRight = 0x0008,
        ButtonMenu = 0x0010, ButtonView = 0x0020, ButtonLeftThumb = 0x0040, ButtonRightThumb = 0x0080,
        ButtonLeftShoulder = 0x0100, ButtonRightShoulder = 0x0200,
        ButtonA = 0x1000, ButtonB = 0x2000, ButtonX = 0x4000, ButtonY = 0x8000;

    private static readonly (ushort Mask, string Label)[] ButtonNames =
    [
        (ButtonView, "⧉ View"),
        (ButtonMenu, "☰ Menü"),
        (ButtonLeftShoulder, "LB"),
        (ButtonRightShoulder, "RB"),
        (ButtonLeftThumb, "L3"),
        (ButtonRightThumb, "R3"),
        (ButtonDpadUp, "D-Pad ↑"),
        (ButtonDpadDown, "D-Pad ↓"),
        (ButtonDpadLeft, "D-Pad ←"),
        (ButtonDpadRight, "D-Pad →"),
        (ButtonA, "A"),
        (ButtonB, "B"),
        (ButtonX, "X"),
        (ButtonY, "Y")
    ];

    /// <summary>The pad's own Fn shortcuts (firmware, work without RW3). RelatedTemplate: the RW3 shortcut that does the
    /// same thing, if any.</summary>
    public static IReadOnlyList<BuiltInShortcutInfo> BuiltInShortcuts { get; } =
    [
        new("Titreşim", "Fn + LB / RB", "Titreşimi azalt / artır", "vib-up"),
        new("Işık", "Fn + ☰ Menü + ⧉ View", "Sonraki ışık efekti", "rgb-next"),
        new("Işık", "Fn + ☰ Menü + ↑ / ↓", "Işık parlaklığı", "rgb-bright-up"),
        new("Işık", "Fn + ☰ Menü + ← / →", "Sabit efektte rengi değiştir"),
        new("Işık", "Fn + ☰ Menü + LB / RB", "Efektin hızı"),
        new("Profil", "Fn + A / B / X / Y", "Profil 1–4'e geç"),
        new("Kulaklık", "Fn + ↑ / ↓", "3.5 mm kulaklığın sesi"),
        new("Kulaklık", "Fn + ← / →", "Oyun / sohbet ses dengesi"),
        new("Kulaklık", "Fn + ⧉ View", "Mikrofonu kapat / aç"),
        new("Bağlantı", "Razer + ☰ Menü + A (2 sn)", "PC moduna geç"),
        new("Bağlantı", "Razer + ☰ Menü + B (2 sn)", "Eşleştirme moduna geç")
    ];

    public static IReadOnlyList<ShortcutAction> AllActions { get; } = Enum.GetValues<ShortcutAction>();

    /// <summary>One-click shortcuts, each ⧉ View + one more button (games rarely press View with something else, and the
    /// 1 s hold rules out the rest).</summary>
    public static IReadOnlyList<ShortcutTemplate> Templates { get; } =
    [
        new("vib-up", ShortcutAction.VibrationLevelUp, (ushort)(ButtonView | ButtonRightShoulder)),
        new("vib-down", ShortcutAction.VibrationLevelDown, (ushort)(ButtonView | ButtonLeftShoulder)),
        new("palm", ShortcutAction.TogglePalmAudio, (ushort)(ButtonView | ButtonDpadUp)),
        new("rgb-power", ShortcutAction.ToggleRgbPower, (ushort)(ButtonView | ButtonDpadDown)),
        new("rgb-next", ShortcutAction.CycleRgbEffect, (ushort)(ButtonView | ButtonDpadRight)),
        new("rgb-bright-up", ShortcutAction.RgbBrightnessUp, (ushort)(ButtonView | ButtonY)),
        new("rgb-bright-down", ShortcutAction.RgbBrightnessDown, (ushort)(ButtonView | ButtonA)),
        new("output-next", ShortcutAction.CycleOutput, (ushort)(ButtonView | ButtonMenu)),
        new("window", ShortcutAction.ToggleWindowVisibility, (ushort)(ButtonView | ButtonDpadLeft)),
    ];

    public static ShortcutTemplate? FindTemplate(string? key) => Templates.FirstOrDefault(t => t.Key == key);

    /// <summary>The shortcut a template adds (1 s hold, enabled).</summary>
    public static UserShortcut FromTemplate(ShortcutTemplate t) => new()
    {
        Name = ActionLabel(t.Action), Kind = ShortcutTriggerKind.ControllerCombo, ControllerButtons = t.Buttons,
        HoldMs = ControllerShortcutTracker.MinHoldMs, Action = t.Action, Enabled = true
    };

    public static string ActionLabel(ShortcutAction action) => action switch
    {
        ShortcutAction.VibrationLevelUp => "Titreşimi artır (+%25)",
        ShortcutAction.VibrationLevelDown => "Titreşimi azalt (−%25)",
        ShortcutAction.CycleOutputLevel => "Titreşim gücünü döndür (%25 → %100)",
        ShortcutAction.RgbBrightnessUp => "Işığı parlat (+%25)",
        ShortcutAction.RgbBrightnessDown => "Işığı kıs (−%25)",
        ShortcutAction.ToggleRgbPower => "Işığı aç / kapat",
        ShortcutAction.CycleRgbEffect => "Sonraki ışık efekti",
        ShortcutAction.TogglePalmAudio => "Sesten titreşimi aç / kapat",
        ShortcutAction.ToggleMelody => "Melodi modunu aç / kapat",
        ShortcutAction.CycleOutput => "Sonraki sanal kol modu",
        ShortcutAction.OutputPhysical => "Kol modu: kolun kendisi",
        ShortcutAction.OutputXbox360 => "Kol modu: Xbox 360",
        ShortcutAction.OutputXboxSeries => "Kol modu: Xbox Series",
        ShortcutAction.OutputDualShock4 => "Kol modu: PS4 (DualShock 4)",
        ShortcutAction.OutputDualSense => "Kol modu: PS5 (DualSense)",
        ShortcutAction.SwitchToXboxMode => "Kolu Xbox moduna geçir",
        ShortcutAction.ToggleWindowVisibility => "RW3 penceresini göster / gizle",
        _ => action.ToString()
    };

    public static List<UserShortcut> CreateDefaultShortcuts() =>
    [
        new UserShortcut
        {
            Id = "def-vib-up",
            Name = "Titreşim Gücünü Artır",
            Kind = ShortcutTriggerKind.ControllerCombo,
            ControllerButtons = (ushort)(ButtonView | ButtonRightShoulder),
            HoldMs = 0,
            Action = ShortcutAction.VibrationLevelUp,
            Enabled = true
        },
        new UserShortcut
        {
            Id = "def-vib-down",
            Name = "Titreşim Gücünü Azalt",
            Kind = ShortcutTriggerKind.ControllerCombo,
            ControllerButtons = (ushort)(ButtonView | ButtonLeftShoulder),
            HoldMs = 0,
            Action = ShortcutAction.VibrationLevelDown,
            Enabled = true
        },
        new UserShortcut
        {
            Id = "def-toggle-audio",
            Name = "Sesten Avuç Titreşimini Aç/Kapat",
            Kind = ShortcutTriggerKind.ControllerCombo,
            ControllerButtons = (ushort)(ButtonView | ButtonDpadUp),
            HoldMs = 0,
            Action = ShortcutAction.TogglePalmAudio,
            Enabled = true
        },
        new UserShortcut
        {
            Id = "def-toggle-rgb",
            Name = "RGB Işıkları Aç/Kapat",
            Kind = ShortcutTriggerKind.ControllerCombo,
            ControllerButtons = (ushort)(ButtonView | ButtonDpadDown),
            HoldMs = 0,
            Action = ShortcutAction.ToggleRgbPower,
            Enabled = true
        },
        new UserShortcut
        {
            Id = "def-cycle-mode",
            Name = "Oyun İçinde Sanal Kol Modu Değiştir",
            Kind = ShortcutTriggerKind.ControllerCombo,
            ControllerButtons = (ushort)(ButtonView | ButtonMenu),
            HoldMs = 400,
            Action = ShortcutAction.CycleOutput,
            Enabled = true
        }
    ];

    public static int CountBits(ushort mask)
    {
        int count = 0;
        while (mask != 0)
        {
            count += mask & 1;
            mask >>= 1;
        }
        return count;
    }

    /// <summary>The buttons alone, e.g. "⧉ View + RB" (no hold time).</summary>
    public static string FormatButtons(ushort mask)
    {
        if (mask == 0) return "Tuş seçilmedi";
        var parts = new List<string>();
        foreach (var (bit, label) in ButtonNames)
        {
            if ((mask & bit) != 0) parts.Add(label);
        }
        if (parts.Count == 0) parts.Add($"0x{mask:X4}");
        return string.Join(" + ", parts);
    }

    public static string FormatControllerCombo(ushort mask, int holdMs = 0)
    {
        if (mask == 0) return "Tuş seçilmedi";
        string combo = FormatButtons(mask);
        holdMs = ControllerShortcutTracker.EffectiveHoldMs(holdMs);
        if (holdMs >= 200)
            combo += $" ({holdMs / 1000.0:0.#} sn basılı)";
        return combo;
    }

    public static string FormatKeyboardHotkey(int modifiers, int vk)
    {
        if (vk <= 0) return "Tuş seçilmedi";
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(VirtualKeyName(vk));
        return string.Join(" + ", parts);
    }

    public static string VirtualKeyName(int vk) => vk switch
    {
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        >= 0x60 and <= 0x69 => "NumPad " + (vk - 0x60),
        0x20 => "Space",
        0x09 => "Tab",
        0x1B => "Esc",
        0x25 => "Sol Ok",
        0x26 => "Yukarı Ok",
        0x27 => "Sağ Ok",
        0x28 => "Aşağı Ok",
        0x2D => "Insert",
        0x2E => "Delete",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        _ => $"VK_0x{vk:X2}"
    };

    /// <summary>
    /// Validates a shortcut before adding/saving:
    /// - Controller combos must have at least 2 buttons (or 1 button with ≥ 500 ms hold) so normal game presses do not collide.
    /// - Keyboard hotkeys must have a non-zero virtual key and at least one modifier (unless F1..F24).
    /// </summary>
    public static (bool Ok, string? Error) Validate(UserShortcut shortcut)
    {
        if (shortcut == null) return (false, "Kısayol boş.");
        if (shortcut.Kind == ShortcutTriggerKind.ControllerCombo)
        {
            int bits = CountBits(shortcut.ControllerButtons);
            if (bits == 0)
                return (false, "Kumandadan en az iki tuş kombinasyonu yakala (örn. ⧉ View + D-Pad ↑).");
            if (bits == 1 && shortcut.HoldMs < 500)
                return (false, "Tek tuş oyunlarla çakışır! Lütfen en az 2 tuşa aynı anda bas ya da basılı tutma süresini 0.5 sn veya üstü seç.");
            return (true, null);
        }
        else
        {
            if (shortcut.VirtualKey <= 0)
                return (false, "Klavyeden bir tuş kombinasyonu yakala (örn. Ctrl + Alt + M).");
            bool isFunctionKey = shortcut.VirtualKey is >= 0x70 and <= 0x87;
            if (shortcut.KeyModifiers == 0 && !isFunctionKey)
                return (false, "Oyunlarla çakışmaması için Ctrl, Alt veya Shift ile birlikte bir tuşa bas (veya F1–F12 kullan).");
            return (true, null);
        }
    }
}

/// <summary>
/// Stateful tracker for controller button combination shortcuts. Evaluates 30 ms ticks and fires each matching combo
/// once per hold cycle when all combo bits are held for at least <see cref="UserShortcut.HoldMs"/>.
/// </summary>
public sealed class ControllerShortcutTracker
{
    /// <summary>Every controller combo must be held this long before it fires. Two-button combos at 0 ms fired during
    /// play: in Banishers, ⧉ View + D-Pad ↑ switched the palm vibration off on 2026-11-24 23:58 and 2026-11-25 21:48,
    /// and the user saw it as "vibration died and never came back" (E-20261125-90). Games press such pairs together;
    /// nobody holds them for a second by accident.</summary>
    public const int MinHoldMs = 1000;

    public static int EffectiveHoldMs(int holdMs) => Math.Max(holdMs, MinHoldMs);

    private readonly Dictionary<string, long> _comboStartTick = new();
    private readonly HashSet<string> _firedThisHold = new();

    public IReadOnlyList<UserShortcut> Evaluate(IReadOnlyList<UserShortcut>? shortcuts, ushort currentButtons, long nowTickMs)
    {
        if (shortcuts == null || shortcuts.Count == 0 || currentButtons == 0)
        {
            if (currentButtons == 0)
            {
                _comboStartTick.Clear();
                _firedThisHold.Clear();
            }
            return [];
        }

        // Order by most specific (more buttons) first so a 3-button combo wins over a 2-button subset.
        List<UserShortcut>? triggered = null;
        foreach (var sc in shortcuts
                     .Where(s => s.Enabled && s.Kind == ShortcutTriggerKind.ControllerCombo && s.ControllerButtons != 0)
                     .OrderByDescending(s => ShortcutManager.CountBits(s.ControllerButtons)))
        {
            bool held = (currentButtons & sc.ControllerButtons) == sc.ControllerButtons;
            if (!held)
            {
                _comboStartTick.Remove(sc.Id);
                _firedThisHold.Remove(sc.Id);
                continue;
            }

            if (_firedThisHold.Contains(sc.Id))
                continue;

            if (!_comboStartTick.TryGetValue(sc.Id, out long startTick))
            {
                startTick = nowTickMs;
                _comboStartTick[sc.Id] = startTick;
            }

            if (nowTickMs - startTick >= EffectiveHoldMs(sc.HoldMs))
            {
                _firedThisHold.Add(sc.Id);
                triggered ??= new List<UserShortcut>();
                triggered.Add(sc);
            }
        }

        return triggered ?? (IReadOnlyList<UserShortcut>)[];
    }
}
