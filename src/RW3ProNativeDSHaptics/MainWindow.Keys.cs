using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RadioButton = System.Windows.Controls.RadioButton;
using CheckBox = System.Windows.Controls.CheckBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace RW3ProNativeDSHaptics;

/// <summary>
/// Keys page. "Arka tuşlar": the back of the pad with a callout per M button saying what it does; click a button (on the
/// drawing or its callout) and pick its job on the right, which is written to the pad at once (class 0x02, 0x0C). With
/// nothing picked the right side holds the ready layouts (<see cref="RemapPresets"/>) and per-game profiles.
/// "Kısayollar": RW3's shortcuts as one list of switches: every ready shortcut (<see cref="ShortcutManager.Templates"/>)
/// is a row whether added or not, and the user's own ones follow; the pad's Fn shortcuts sit beside it for reference.
/// </summary>
public partial class MainWindow
{
    private sealed record ShortcutActionOption(ShortcutAction Action, string Label);
    private sealed record PresetRow(string Id, string Name, string Games, string Description, Visibility CheckVisibility,
        System.Windows.Media.Brush CheckBrush, string CheckTip);

    /// <summary>Whether the pad holds RW3's active profile, from the pad's own answers (E-20261205-98).</summary>
    private enum PadSync { Unknown, Writing, Synced, SentUnverified, Failed }
    private PadSync _padSync = PadSync.Unknown;
    private sealed record ShortcutRow(string Key, string Label, string Sub, Visibility SubVisibility, string Combo, bool On,
        double LabelOpacity, Visibility DeleteVisibility);
    private sealed record BuiltInRow(string Combo, string Description);

    private PadArt? _backArt;
    private MButtonId? _pickedMButton;
    private bool _profileUiUpdating;
    private readonly Dictionary<RemapTarget, RadioButton> _targetTiles = new();
    /// <summary>Capturing new keys for an existing shortcut row (its key), not for the "new shortcut" editor.</summary>
    private string? _captureRowKey;

    // ───────────────────────── setup ─────────────────────────

    private void InitializeShortcutsUi()
    {
        if (_settings.Shortcuts == null || _settings.Shortcuts.Count == 0)
        {
            _settings.Shortcuts = ShortcutManager.CreateDefaultShortcuts();
            try { _store.Save(_settings); } catch { }
        }
        ShortcutsBackgroundCheck.IsChecked = _settings.BackgroundShortcutsEnabled;
        ShortcutActionCombo.ItemsSource = ShortcutManager.AllActions
            .Select(a => new ShortcutActionOption(a, ShortcutManager.ActionLabel(a)))
            .ToList();
        ShortcutActionCombo.SelectedIndex = 0;
        BuiltInShortcutsList.ItemsSource = ShortcutManager.BuiltInShortcuts.Select(b => new BuiltInRow(b.Combo, b.Description)).ToList();
        UpdateShortcutDraftDisplay();
        RefreshUserShortcutsList();
        InitializeProfilesAndVisualUi();
    }

    private void InitializeProfilesAndVisualUi()
    {
        if (_settings.ControllerProfiles == null || _settings.ControllerProfiles.Count < 4)
        {
            _settings.ControllerProfiles = WolverineRemapAndProfiles.CreateDefaultProfiles();
            try { _store.Save(_settings); } catch { }
        }
        _settings.ActiveProfileSlot = Math.Clamp(_settings.ActiveProfileSlot, 1, 4);

        _profileUiUpdating = true;
        try { ProfileRadio(_settings.ActiveProfileSlot).IsChecked = true; }
        finally { _profileUiUpdating = false; }

        if (_backArt == null)
        {
            _backArt = PadArt.BackWithCallouts();
            BackPadHost.Child = _backArt.Root;
            foreach (var (id, shape) in _backArt.MButtons) shape.MouseLeftButtonDown += (_, _) => PickMButton(id);
            foreach (var (id, co) in _backArt.Callouts) co.Box.MouseLeftButtonDown += (_, _) => PickMButton(id);
            BuildTargetTiles();
        }
        LoadActiveProfileIntoUi();
        InitializePresetsAndGameRules();
        // every (re)connect: write RW3's four profiles to the pad and select the active one
        WinUsbGipTransport.UserProfiles = () =>
        {
            var (profiles, active) = Dispatcher.Invoke(() => (
                (_settings.ControllerProfiles ?? WolverineRemapAndProfiles.CreateDefaultProfiles())
                    .Select(p => new ControllerProfile { Slot = p.Slot, Name = p.Name, M1 = p.M1, M2 = p.M2, M3 = p.M3, M4 = p.M4, M5 = p.M5, M6 = p.M6 }).ToList(),
                _settings.ActiveProfileSlot));
            Dispatcher.BeginInvoke(() => SetPadSync(PadSync.Writing, "Kol bağlandı, profiller yazılıyor…"));
            var (ok, msg) = WolverineRemapAndProfiles.SyncAllProfiles(profiles, active);
            bool verified = WolverineRemapAndProfiles.LastApplyVerified;
            Dispatcher.BeginInvoke(() => SetPadSync(ok ? (verified ? PadSync.Synced : PadSync.SentUnverified) : PadSync.Failed, msg));
            return (ok ? "ok, " : "failed, ") + msg;
        };
        SetPadSync(PadSync.Unknown, null);
    }

    private void SetPadSync(PadSync state, string? detail)
    {
        _padSync = state;
        (string text, System.Windows.Media.Brush brush) = state switch
        {
            PadSync.Synced => ("Kolda", GoodBrush),
            PadSync.Writing => ("Kola yazılıyor…", MutedBrush),
            PadSync.SentUnverified => ("Gönderildi, doğrulanamadı", MutedBrush),
            PadSync.Failed => ("Kola yazılmadı", WarnBrush),
            _ => (WinUsbGipTransport.Shared.IsOpen ? "Kolda olduğu doğrulanmadı" : "Kol bağlı değil", MutedBrush)
        };
        PadSyncText.Text = text;
        PadSyncDot.Fill = brush;
        PadSyncBadge.ToolTip = detail ?? "Kol her atamayı onaylayınca yeşil olur.";
        RefreshPresetRows();
    }

    /// <summary>Result of a write to the pad: state from the pad's answers, text for the status line.</summary>
    private void ReportPadWrite(bool ok, string text)
    {
        bool verified = WolverineRemapAndProfiles.LastApplyVerified;
        SetPadSync(ok ? (verified ? PadSync.Synced : PadSync.SentUnverified) : PadSync.Failed, ok ? null : text);
        SetRemapStatus(ok ? text : "⚠ " + text, ok);
    }

    private RadioButton ProfileRadio(int slot) => slot switch { 2 => ProfileBtn2, 3 => ProfileBtn3, 4 => ProfileBtn4, _ => ProfileBtn1 };

    private ControllerProfile ActiveProfile
    {
        get
        {
            _settings.ControllerProfiles ??= WolverineRemapAndProfiles.CreateDefaultProfiles();
            int idx = Math.Clamp(_settings.ActiveProfileSlot, 1, 4) - 1;
            while (_settings.ControllerProfiles.Count <= idx)
                _settings.ControllerProfiles.Add(new ControllerProfile { Slot = _settings.ControllerProfiles.Count + 1, Name = $"Profil {_settings.ControllerProfiles.Count + 1}" });
            return _settings.ControllerProfiles[idx];
        }
    }

    private void KeysTab_Checked(object sender, RoutedEventArgs e)
    {
        if (KeysPanelBack == null || KeysPanelMine == null) return;
        bool back = KeysTabBack.IsChecked == true;
        KeysPanelBack.Visibility = back ? Visibility.Visible : Visibility.Collapsed;
        KeysPanelMine.Visibility = back ? Visibility.Collapsed : Visibility.Visible;
        KeysProfileBar.Visibility = back ? Visibility.Visible : Visibility.Hidden;
        if (back) StopShortcutCapture();
    }

    // ───────────────────────── M1–M6 ─────────────────────────

    private static readonly (string Title, RemapTarget[] Targets, int Columns)[] TargetGroups =
    [
        ("Yüz tuşları", [RemapTarget.A, RemapTarget.B, RemapTarget.X, RemapTarget.Y], 4),
        ("Omuz ve tetik", [RemapTarget.LB, RemapTarget.RB, RemapTarget.LT, RemapTarget.RT], 4),
        ("Çubuğa basma", [RemapTarget.L3, RemapTarget.R3], 4),
        ("Yön tuşları", [RemapTarget.DpadUp, RemapTarget.DpadDown, RemapTarget.DpadLeft, RemapTarget.DpadRight], 4),
        ("Diğer", [RemapTarget.View, RemapTarget.Menu, RemapTarget.SensitivityClutch, RemapTarget.Disabled], 2),
    ];

    private static string TileLabel(RemapTarget t) => t switch
    {
        RemapTarget.DpadUp => "↑", RemapTarget.DpadDown => "↓", RemapTarget.DpadLeft => "←", RemapTarget.DpadRight => "→",
        RemapTarget.View => "⧉ View", RemapTarget.Menu => "☰ Menü",
        RemapTarget.SensitivityClutch => "Hassasiyet freni", RemapTarget.Disabled => "Kapalı",
        _ => t.ToString()
    };

    /// <summary>What a callout says the button does.</summary>
    private static string TargetFriendly(RemapTarget t) => t switch
    {
        RemapTarget.L3 => "L3 · sol çubuk", RemapTarget.R3 => "R3 · sağ çubuk",
        RemapTarget.DpadUp => "Yön ↑", RemapTarget.DpadDown => "Yön ↓", RemapTarget.DpadLeft => "Yön ←", RemapTarget.DpadRight => "Yön →",
        RemapTarget.View => "⧉ View", RemapTarget.Menu => "☰ Menü",
        RemapTarget.SensitivityClutch => "Hassasiyet freni", RemapTarget.Disabled => "Kapalı",
        _ => t + " tuşu"
    };

    private void BuildTargetTiles()
    {
        var tile = (Style)FindResource("Tile");
        foreach (var (title, targets, columns) in TargetGroups)
        {
            RemapTargetPanel.Children.Add(new TextBlock { Text = title, FontSize = 11.5, Foreground = MutedBrush, Margin = new Thickness(0, 0, 0, 6) });
            var grid = new UniformGrid { Columns = columns, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var t in targets)
            {
                var rb = new RadioButton { Style = tile, GroupName = "RemapTarget", Tag = t, Content = TileLabel(t), ToolTip = WolverineRemapAndProfiles.TargetFullLabel(t) };
                System.Windows.Automation.AutomationProperties.SetName(rb, WolverineRemapAndProfiles.TargetFullLabel(t));
                rb.Click += RemapTile_Click;
                _targetTiles[t] = rb;
                grid.Children.Add(rb);
            }
            RemapTargetPanel.Children.Add(grid);
        }
    }

    private void LoadActiveProfileIntoUi()
    {
        var prof = ActiveProfile;
        _profileUiUpdating = true;
        try { ProfileNameBox.Text = prof.Name; }
        finally { _profileUiUpdating = false; }
        UpdateBackArt();
        RefreshPresetRows();
    }

    private void UpdateBackArt()
    {
        if (_backArt == null) return;
        var prof = ActiveProfile;
        foreach (var (id, co) in _backArt.Callouts)
        {
            var t = prof.Get(id);
            co.Value.Text = TargetFriendly(t);
            co.Value.Foreground = t == RemapTarget.Disabled ? MutedBrush : System.Windows.Media.Brushes.White;
        }
        _backArt.SetSelected(_pickedMButton);
        if (_pickedMButton is { } picked && _targetTiles.TryGetValue(prof.Get(picked), out var rb)) rb.IsChecked = true;
    }

    private void PickMButton(MButtonId id)
    {
        _pickedMButton = id;
        string name = PadArt.MName(id);
        string where = name.Contains('·') ? name[(name.IndexOf('·') + 1)..].Trim() : name;
        RemapPickerTitle.Text = id.ToString();
        RemapPickerSub.Text = char.ToUpper(where[0]) + where[1..];
        RemapHomePanel.Visibility = Visibility.Collapsed;
        RemapPickerPanel.Visibility = Visibility.Visible;
        UpdateBackArt();
    }

    private void RemapPickerClose_Click(object sender, RoutedEventArgs e)
    {
        _pickedMButton = null;
        RemapPickerPanel.Visibility = Visibility.Collapsed;
        RemapHomePanel.Visibility = Visibility.Visible;
        UpdateBackArt();
    }

    private void RemapTile_Click(object sender, RoutedEventArgs e)
    {
        if (_pickedMButton is not { } id || sender is not FrameworkElement { Tag: RemapTarget target }) return;
        var prof = ActiveProfile;
        prof.Set(id, target);
        try { _store.Save(_settings); } catch { }
        UpdateBackArt();
        RefreshPresetRows();

        int slot = prof.Slot;
        SetRemapStatus($"{id} → {TargetFriendly(target)} yazılıyor…", null);
        SetPadSync(PadSync.Writing, null);
        Task.Run(() =>
        {
            var (ok, msg) = WolverineRemapAndProfiles.ApplyButtonRemap(slot, id, target);
            Dispatcher.BeginInvoke(() => ReportPadWrite(ok, ok ? $"✓ {id} artık {TargetFriendly(target)} (profil {slot})." : msg));
        });
    }

    private void SetRemapStatus(string text, bool? ok)
    {
        RemapStatusText.Text = text;
        RemapStatusText.Foreground = ok == false ? WarnBrush : MutedBrush;
    }

    private void ProfileSlot_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _profileUiUpdating || sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int slot)) return;
        _settings.ActiveProfileSlot = Math.Clamp(slot, 1, 4);
        try { _store.Save(_settings); } catch { }
        LoadActiveProfileIntoUi();

        // the whole profile, not only the switch: the pad must hold what this profile shows
        ProfileApplyAll_Click(sender, e);
    }

    private void ProfileName_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _profileUiUpdating) return;
        string text = ProfileNameBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) text = $"Profil {_settings.ActiveProfileSlot}";
        ActiveProfile.Name = text;
        ProfileNameBox.Text = text;
        try { _store.Save(_settings); } catch { }
    }

    /// <summary>Writes all six buttons of the active profile to its slot on the pad (the pad switches to it).</summary>
    private void ProfileApplyAll_Click(object sender, RoutedEventArgs e)
    {
        var prof = ActiveProfile;
        SetRemapStatus("Kola yazılıyor…", null);
        SetPadSync(PadSync.Writing, null);
        Task.Run(() =>
        {
            var (ok, msg) = WolverineRemapAndProfiles.ApplyFullProfile(prof);
            Dispatcher.BeginInvoke(() => ReportPadWrite(ok, ok ? $"✓ Profil {prof.Slot} kola yazıldı." : msg));
        });
    }

    // ── ready layouts ──

    private void RefreshPresetRows()
    {
        var prof = ActiveProfile;
        bool onPad = _padSync == PadSync.Synced;
        RemapPresetList.ItemsSource = RemapPresets.All.Select(p => new PresetRow(p.Id, p.Name, FirstSentence(p.Description), p.Description,
            WolverineRemapAndProfiles.AllMButtons.All(b => p.Get(b) == prof.Get(b)) ? Visibility.Visible : Visibility.Collapsed,
            onPad ? GoodBrush : WarnBrush,
            onPad ? "Bu düzen kolda (kol onayladı)." : "RW3'te seçili, ama kolda olduğu doğrulanmadı: \"Kola tekrar yaz\"a bas.")).ToList();
    }

    private static string FirstSentence(string s)
    {
        int i = s.IndexOf(". ", StringComparison.Ordinal);
        return i > 0 ? s[..i] : s.TrimEnd('.');
    }

    private void RemapPresetApply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || RemapPresets.Find(id) is not { } preset) return;
        preset.ApplyTo(ActiveProfile, rename: true);
        try { _store.Save(_settings); } catch { }
        LoadActiveProfileIntoUi();
        ProfileApplyAll_Click(sender, e);
    }

    // ── per-game profiles ──

    private void InitializePresetsAndGameRules()
    {
        _settings.GameProfileRules ??= new List<GameProfileRule>();
        AutoGameProfilesCheck.IsChecked = _settings.AutoGameProfiles;
        GameRulesPanel.Visibility = _settings.AutoGameProfiles ? Visibility.Visible : Visibility.Collapsed;
        RefreshGameRules();
    }

    private void RefreshGameRules()
    {
        GameRulesList.ItemsSource = null;
        GameRulesList.ItemsSource = _settings.GameProfileRules;
    }

    private void AutoGameProfiles_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.AutoGameProfiles = AutoGameProfilesCheck.IsChecked == true;
        GameRulesPanel.Visibility = _settings.AutoGameProfiles ? Visibility.Visible : Visibility.Collapsed;
        _appliedGameRule = null;
        try { _store.Save(_settings); } catch { }
    }

    // The last application in front that is not RW3 (the button is pressed in RW3, so "the game" is the one before).
    private string? _lastOtherForeground;
    private string? _appliedGameRule;
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "searchhost", "startmenuexperiencehost", "shellexperiencehost", "applicationframehost", "lockapp",
        "taskmgr", "opera", "chrome", "msedge", "firefox", "brave", "claude", "chatgpt", "codex", "code", "discord", "steam",
        "steamwebhelper", "xboxpcapp", "xboxpcappce", "xboxpcappft", "gamebar", "credentialuibroker", "tailscale-ipn",
        "windowsterminal", "powershell", "cmd", "rw3testrange", "notepad", "spotify", "whatsapp", "telegram"
    };

    private void WatchForegroundGame()
    {
        string? name = null;
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero && GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid != Environment.ProcessId)
                using (var proc = System.Diagnostics.Process.GetProcessById((int)pid)) name = proc.ProcessName;
        }
        catch { }
        if (string.IsNullOrEmpty(name) || NotGames.Contains(name)) return;
        _lastOtherForeground = name;
        if (!_settings.AutoGameProfiles || _settings.GameProfileRules is not { Count: > 0 } rules) return;
        var rule = rules.FirstOrDefault(r => string.Equals(r.Process, name, StringComparison.OrdinalIgnoreCase));
        if (rule == null || string.Equals(_appliedGameRule, rule.Process, StringComparison.OrdinalIgnoreCase)) return;
        _appliedGameRule = rule.Process;
        int slot = Math.Clamp(rule.Slot, 1, 4);
        DiagnosticsService.Info($"Pad profile: {rule.Game} in front → onboard profile {slot}.");
        Task.Run(() =>
        {
            var (ok, msg) = WolverineRemapAndProfiles.ApplyProfileSwitch(slot);
            Dispatcher.BeginInvoke(() =>
            {
                if (ok && _settings.ActiveProfileSlot != slot)
                {
                    _settings.ActiveProfileSlot = slot;
                    _profileUiUpdating = true;
                    try { ProfileRadio(slot).IsChecked = true; }
                    finally { _profileUiUpdating = false; }
                    LoadActiveProfileIntoUi();
                }
                GameRuleStatus.Text = ok ? $"✓ {rule.Game} öne geldi, kol profil {slot}'e geçti." : $"⚠ {rule.Game}: profil değiştirilemedi ({msg}).";
                if (!ok) SetPadSync(PadSync.Failed, msg);
                else if (_padSync != PadSync.Failed) SetPadSync(WolverineRemapAndProfiles.LastApplyVerified ? PadSync.Synced : PadSync.SentUnverified, null);
                GameRuleStatus.Foreground = ok ? MutedBrush : WarnBrush;
            });
        });
    }

    private void GameRuleAdd_Click(object sender, RoutedEventArgs e)
    {
        string? proc = _lastOtherForeground;
        if (string.IsNullOrEmpty(proc))
        {
            GameRuleStatus.Text = "Önce oyunu açıp bir kez öne getir, sonra buraya dönüp yine bas.";
            GameRuleStatus.Foreground = WarnBrush;
            return;
        }
        int slot = Math.Clamp(_settings.ActiveProfileSlot, 1, 4);
        var suggestion = RemapPresets.SuggestFor(proc);
        string game = suggestion?.Game ?? proc;
        _settings.GameProfileRules ??= new List<GameProfileRule>();
        _settings.GameProfileRules.RemoveAll(r => string.Equals(r.Process, proc, StringComparison.OrdinalIgnoreCase));
        _settings.GameProfileRules.Add(new GameProfileRule { Process = proc, Game = game, Slot = slot });
        _appliedGameRule = null;
        try { _store.Save(_settings); } catch { }
        RefreshGameRules();
        GameRuleStatus.Text = suggestion is { } sug
            ? $"✓ {game} → profil {slot}. Bu oyun için önerilen düzen: {sug.Preset.Name}."
            : $"✓ {game} → profil {slot}.";
        GameRuleStatus.Foreground = MutedBrush;
        ProfileApplyAll_Click(sender, e);   // the slot holds this profile on the pad
    }

    private void GameRuleDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string proc } || _settings.GameProfileRules == null) return;
        _settings.GameProfileRules.RemoveAll(r => string.Equals(r.Process, proc, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(_appliedGameRule, proc, StringComparison.OrdinalIgnoreCase)) _appliedGameRule = null;
        try { _store.Save(_settings); } catch { }
        RefreshGameRules();
    }

    // ───────────────────────── RW3 shortcuts ─────────────────────────

    private static string ComboText(UserShortcut sc) => sc.Kind == ShortcutTriggerKind.KeyboardHotkey
        ? ShortcutManager.FormatKeyboardHotkey(sc.KeyModifiers, sc.VirtualKey)
        : ComboText(sc.ControllerButtons, sc.HoldMs);

    private static string ComboText(ushort buttons, int holdMs)
    {
        int hold = ControllerShortcutTracker.EffectiveHoldMs(holdMs);
        return ShortcutManager.FormatButtons(buttons) + (hold > ControllerShortcutTracker.MinHoldMs ? $" · {hold / 1000.0:0.#} sn" : "");
    }

    /// <summary>The user's controller shortcut that a ready shortcut row stands for (first one with that action).</summary>
    private UserShortcut? TemplateShortcut(ShortcutTemplate t) =>
        _settings.Shortcuts?.FirstOrDefault(s => s.Kind == ShortcutTriggerKind.ControllerCombo && s.Action == t.Action);

    private void RefreshUserShortcutsList()
    {
        if (ShortcutRowsList == null) return;
        var list = _settings.Shortcuts ?? new List<UserShortcut>();
        var used = new HashSet<UserShortcut>();
        var rows = new List<ShortcutRow>();
        foreach (var t in ShortcutManager.Templates)
        {
            var sc = TemplateShortcut(t);
            if (sc != null) used.Add(sc);
            bool on = sc?.Enabled == true;
            rows.Add(new ShortcutRow("t:" + t.Key, ShortcutManager.ActionLabel(t.Action), "", Visibility.Collapsed,
                sc != null ? ComboText(sc) : ComboText(t.Buttons, 0), on, on ? 1 : 0.6, Visibility.Collapsed));
        }
        foreach (var sc in list.Where(s => !used.Contains(s)))
        {
            bool key = sc.Kind == ShortcutTriggerKind.KeyboardHotkey;
            rows.Add(new ShortcutRow("u:" + sc.Id, sc.ActionDisplay, key ? "Klavye" : "Kendi kısayolun", Visibility.Visible,
                ComboText(sc), sc.Enabled, sc.Enabled ? 1 : 0.6, Visibility.Visible));
        }
        ShortcutRowsList.ItemsSource = rows;
    }

    private void SetShortcutStatus(string text, bool? ok)
    {
        ShortcutStatusText.Text = text;
        ShortcutStatusText.Foreground = ok == false ? WarnBrush : ok == true ? GoodBrush : MutedBrush;
    }

    /// <summary>Another enabled shortcut already on these keys, if any.</summary>
    private UserShortcut? Clash(UserShortcut sc) => _settings.Shortcuts?.FirstOrDefault(o => !ReferenceEquals(o, sc) && o.Enabled && o.Kind == sc.Kind &&
        (sc.Kind == ShortcutTriggerKind.ControllerCombo
            ? o.ControllerButtons == sc.ControllerButtons
            : o.KeyModifiers == sc.KeyModifiers && o.VirtualKey == sc.VirtualKey));

    /// <summary>The shortcut behind a row; a ready row that was never added gets one (from its template) when create.</summary>
    private UserShortcut? RowShortcut(string key, bool create)
    {
        _settings.Shortcuts ??= new List<UserShortcut>();
        if (key.StartsWith("u:", StringComparison.Ordinal)) return _settings.Shortcuts.FirstOrDefault(s => s.Id == key[2..]);
        if (ShortcutManager.FindTemplate(key[2..]) is not { } t) return null;
        var sc = TemplateShortcut(t);
        if (sc == null && create)
        {
            sc = ShortcutManager.FromTemplate(t);
            sc.Enabled = false;
            _settings.Shortcuts.Add(sc);
        }
        return sc;
    }

    private void SaveShortcuts()
    {
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol kaydı", ex); }
        RegisterWindowHotkeys();
        RefreshUserShortcutsList();
    }

    private void ShortcutRowToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string key } cb || RowShortcut(key, create: true) is not { } sc) return;
        bool on = cb.IsChecked == true;
        if (on && Clash(sc) is { } other)
        {
            SetShortcutStatus($"{ComboText(sc)} zaten \"{other.ActionDisplay}\" için kullanılıyor. Önce birinin tuşlarını değiştir.", false);
            RefreshUserShortcutsList();
            return;
        }
        sc.Enabled = on;
        SaveShortcuts();
        SetShortcutStatus(on ? $"✓ Açıldı: {ComboText(sc)} → {sc.ActionDisplay}" : $"Kapatıldı: {sc.ActionDisplay}", on ? true : null);
    }

    private void ShortcutRowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key } || !key.StartsWith("u:", StringComparison.Ordinal) || _settings.Shortcuts == null) return;
        _settings.Shortcuts.RemoveAll(s => s.Id == key[2..]);
        SaveShortcuts();
        SetShortcutStatus("Kısayol silindi.", null);
    }

    /// <summary>Click on a row's keys: listen for new ones (pad or keyboard, as the row is).</summary>
    private void ShortcutComboChange_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key }) return;
        bool same = _captureRowKey == key;
        StopShortcutCapture();
        if (same) { SetShortcutStatus("Vazgeçildi.", null); return; }
        var sc = RowShortcut(key, create: false);
        _captureRowKey = key;
        if (sc?.Kind == ShortcutTriggerKind.KeyboardHotkey)
        {
            _capturingKeyShortcut = true;
            PreviewKeyDown -= Window_ShortcutCapturePreviewKeyDown;
            PreviewKeyDown += Window_ShortcutCapturePreviewKeyDown;
            Focus();
            SetShortcutStatus("Klavyede yeni tuşlara bas (Esc: vazgeç)…", null);
        }
        else
        {
            _capturingPadShortcut = true;
            _capturedPadPeakMask = 0;
            SetShortcutStatus("Kolda yeni tuşlara birlikte bas ve bırak (tekrar tıkla: vazgeç)…", null);
        }
    }

    /// <summary>New keys captured for a row: check them, then use them (and turn the shortcut on).</summary>
    private void ApplyCaptureToRow(string key, ushort buttons, int mods, int vk)
    {
        if (RowShortcut(key, create: true) is not { } sc) return;
        var trial = new UserShortcut
        {
            Kind = sc.Kind, Action = sc.Action, Enabled = true,
            ControllerButtons = buttons, HoldMs = ShortcutManager.CountBits(buttons) == 1 ? 2000 : ControllerShortcutTracker.MinHoldMs,
            KeyModifiers = mods, VirtualKey = vk
        };
        var (ok, err) = ShortcutManager.Validate(trial);
        if (!ok) { SetShortcutStatus("⚠ " + err, false); RefreshUserShortcutsList(); return; }
        if (Clash(trial) is { } other && !ReferenceEquals(other, sc))
        {
            SetShortcutStatus($"{ComboText(trial)} zaten \"{other.ActionDisplay}\" için kullanılıyor.", false);
            return;
        }
        sc.ControllerButtons = trial.ControllerButtons;
        sc.HoldMs = trial.HoldMs;
        sc.KeyModifiers = trial.KeyModifiers;
        sc.VirtualKey = trial.VirtualKey;
        sc.Enabled = true;
        SaveShortcuts();
        SetShortcutStatus($"✓ {sc.ActionDisplay}: {ComboText(sc)}", true);
    }

    // ── "new shortcut" editor ──

    private void ShortcutNew_Click(object sender, RoutedEventArgs e)
    {
        ShortcutEditor.Visibility = Visibility.Visible;
        ShortcutNewBtn.Visibility = Visibility.Collapsed;
    }

    private void ShortcutEditorCancel_Click(object sender, RoutedEventArgs e)
    {
        StopShortcutCapture();
        ShortcutEditor.Visibility = Visibility.Collapsed;
        ShortcutNewBtn.Visibility = Visibility.Visible;
    }

    private void UpdateShortcutDraftDisplay()
    {
        if (ShortcutCapturedText == null) return;
        ShortcutCapturedText.Text = ShortcutKindPad.IsChecked == true
            ? ComboText(_draftPadButtons, _draftHoldMs)
            : ShortcutManager.FormatKeyboardHotkey(_draftKeyModifiers, _draftVirtualKey);
    }

    private void ShortcutsBackground_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.BackgroundShortcutsEnabled = ShortcutsBackgroundCheck.IsChecked == true;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol ayarı", ex); }
        RegisterWindowHotkeys();
    }

    private void ShortcutKind_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        StopShortcutCapture();
        UpdateShortcutDraftDisplay();
    }

    private void ShortcutCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingPadShortcut || _capturingKeyShortcut)
        {
            StopShortcutCapture();
            return;
        }
        _captureRowKey = null;
        ShortcutCaptureBtn.Content = "Vazgeç";
        if (ShortcutKindPad.IsChecked == true)
        {
            _capturingPadShortcut = true;
            _capturedPadPeakMask = 0;
            ShortcutCapturedText.Text = "Kolda tuşlara birlikte bas ve bırak…";
        }
        else
        {
            _capturingKeyShortcut = true;
            ShortcutCapturedText.Text = "Klavyede tuşlara bas (örn. Ctrl + Alt + M)…";
            PreviewKeyDown -= Window_ShortcutCapturePreviewKeyDown;
            PreviewKeyDown += Window_ShortcutCapturePreviewKeyDown;
            Focus();
        }
    }

    private void StopShortcutCapture()
    {
        _capturingPadShortcut = false;
        _capturingKeyShortcut = false;
        _captureRowKey = null;
        PreviewKeyDown -= Window_ShortcutCapturePreviewKeyDown;
        if (ShortcutCaptureBtn != null) ShortcutCaptureBtn.Content = "Tuşlara bas…";
        UpdateShortcutDraftDisplay();
    }

    private void HandleShortcutPadCaptureTick(ushort currentButtons)
    {
        if (currentButtons != 0)
        {
            _capturedPadPeakMask |= currentButtons;
            string now = ShortcutManager.FormatButtons(_capturedPadPeakMask);
            if (_captureRowKey != null) SetShortcutStatus("Basılıyor: " + now, null);
            else ShortcutCapturedText.Text = "Basılıyor: " + now;
            return;
        }
        if (_capturedPadPeakMask == 0) return;

        // released after at least one press: that's the combo
        ushort mask = _capturedPadPeakMask;
        string? row = _captureRowKey;
        StopShortcutCapture();
        if (row != null) { ApplyCaptureToRow(row, mask, 0, 0); return; }
        _draftPadButtons = mask;
        // a single button is pressed all the time in games: hold it 2 s (combos need at least 1 s anyway)
        _draftHoldMs = ShortcutManager.CountBits(mask) == 1 ? 2000 : ControllerShortcutTracker.MinHoldMs;
        UpdateShortcutDraftDisplay();
    }

    private void Window_ShortcutCapturePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturingKeyShortcut) return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            StopShortcutCapture();
            SetShortcutStatus("Vazgeçildi.", null);
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        int mods = 0;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= ShortcutManager.ModControl;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= ShortcutManager.ModAlt;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= ShortcutManager.ModShift;
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= ShortcutManager.ModWin;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;

        string? row = _captureRowKey;
        StopShortcutCapture();
        if (row != null) { ApplyCaptureToRow(row, 0, mods, vk); return; }
        _draftKeyModifiers = mods;
        _draftVirtualKey = vk;
        UpdateShortcutDraftDisplay();
    }

    private void ShortcutAdd_Click(object sender, RoutedEventArgs e)
    {
        StopShortcutCapture();
        var action = ShortcutActionCombo.SelectedItem is ShortcutActionOption opt ? opt.Action : ShortcutAction.CycleOutput;
        bool pad = ShortcutKindPad.IsChecked == true;
        var sc = new UserShortcut
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = ShortcutManager.ActionLabel(action),
            Kind = pad ? ShortcutTriggerKind.ControllerCombo : ShortcutTriggerKind.KeyboardHotkey,
            ControllerButtons = pad ? _draftPadButtons : (ushort)0,
            HoldMs = pad ? _draftHoldMs : 0,
            KeyModifiers = pad ? 0 : _draftKeyModifiers,
            VirtualKey = pad ? 0 : _draftVirtualKey,
            Action = action,
            Enabled = true
        };
        var (ok, err) = ShortcutManager.Validate(sc);
        if (!ok) { SetShortcutStatus("⚠ " + err, false); return; }
        if (Clash(sc) is { } other)
        {
            SetShortcutStatus($"{ComboText(sc)} zaten \"{other.ActionDisplay}\" için kullanılıyor.", false);
            return;
        }
        _settings.Shortcuts ??= new List<UserShortcut>();
        _settings.Shortcuts.Add(sc);
        SaveShortcuts();
        ShortcutEditorCancel_Click(sender, e);
        SetShortcutStatus($"✓ Eklendi: {ComboText(sc)} → {sc.ActionDisplay}", true);
    }
}
