using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;

namespace RW3ProNativeDSHaptics;

/// <summary>
/// Main window: three top tabs (Genel kullanım / Test / Ayarlar), no scrolling.
/// Evidence rules are unchanged: an API call or a started engine is never shown as
/// physical success; only the user's "Hissettim" answer records a felt pulse.
/// </summary>
public partial class MainWindow : Window
{
    private readonly SettingsStore _store = new();
    private readonly UserSettings _settings;
    private readonly XInputHaptics _rumble = new();
    private readonly UpdateService _updates = new();
    private readonly NativeBridgeService _bridge = new();
    private readonly PerformanceMonitor _performance = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private readonly List<Forms.ToolStripMenuItem> _outputMenus = new();
    private Forms.ToolStripMenuItem? _palmMenu;

    private bool _busy, _initialized, _realExit;
    // Mode orchestration lives in HapticOrchestrator; these forward to it so the UI code reads as before.
    private HapticOrchestrator _orch = null!;
    private RunState _run { get => _orch.Run; set => _orch.Run = value; }
    private string? _lastErrorNoted { get => _orch.LastError; set => _orch.LastError = value; }
    private UpdateInfo? _availableUpdate;
    private ProcessPriorityClass? _originalPriority;
    private int _tickCount;
    private CancellationTokenSource? _testCancel;

    // Test tab state
    private HapticTestChannel? _askingSide;
    private ushort _prevPadButtons;
    private readonly DispatcherTimer _padTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };

    private static readonly Brush GoodBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C));
    private static readonly Brush BadBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B));
    private static readonly Brush WarnBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xB5, 0x47));
    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(0x93, 0xA2, 0xBF));

    public MainWindow()
    {
        InitializeComponent();
        PreviewKeyDown += CalibKeyDown;
        var demoChoices = new List<ChannelLabScene>();
        foreach (var demo in NativeDemoSignals.All)
            demoChoices.Add(new ChannelLabScene("demo:" + demo, NativeDemoSignals.Title(demo), demo));
        DemoSceneCombo.ItemsSource = demoChoices;
        GameSimCombo.ItemsSource = GameSignalSimulator.Scenes;
        GameSimCombo.SelectedIndex = 0;
        DemoSceneCombo.SelectedIndex = 0;
        ChannelSceneCombo.ItemsSource = DualSenseChannelFixtures.Scenes;
        ChannelSceneCombo.SelectedIndex = 0;
        _settings = _store.Load();
        _orch = new HapticOrchestrator(_bridge, _rumble, _settings)
        {
            SelectedMode = () => SelectedMode,
            Busy = () => _busy,
            Exiting = () => _realExit,
            Plan = () => OutputMatrix.Plan(_output, _features),
            SetAudioPriority = SetAudioPriority,
            RestartElevated = RestartElevated,
            StartVirtualBridge = StartVirtualBridgeAsync,
            OfferBridgeSetup = OfferBridgeSetupAsync,
            Changed = RefreshStatus
        };
        _settings.OutputLevelPercent = HapticOutputLevel.Limit(_settings.OutputLevelPercent);
        _rumble.PreferredIndex = _settings.PreferredXInputSlot;
        _rumble.OutputLevelPercent = _settings.OutputLevelPercent;
        _bridge.OutputLevelPercent = _settings.OutputLevelPercent;
        _bridge.SourceGainPercent = _settings.NativeGainPercent;
        if (_settings.ExperimentalMultiband && _settings.OutputMethod == 0) _settings.OutputMethod = (int)SensaOutputMethod.Multiband;
        _settings.ExperimentalMultiband = false;
        _settings.OutputMethod = Math.Clamp(_settings.OutputMethod, 0, 3);
        _bridge.OutputMethod = (SensaOutputMethod)_settings.OutputMethod;
        _settings.Transport = Math.Clamp(_settings.Transport, 0, 1);
        // Standalone install: without the licensed Razer DLLs the Synapse path cannot run, Direct USB can.
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "HAR.dll")) || !File.Exists(Path.Combine(AppContext.BaseDirectory, "Interhaptics.RazerProvider.dll")))
        {
            if (_settings.Transport != 1) DiagnosticsService.Info("Razer DLLs not present: using Direct USB.");
            _settings.Transport = 1;
            TransportSynapse.IsEnabled = false;
        }
        _bridge.Transport = (SensaTransport)_settings.Transport;
        (_settings.Transport == 1 ? TransportDirect : TransportSynapse).IsChecked = true;
        _bridge.AudioSensitivityPercent = _settings.AudioSensitivityPercent;
        _bridge.HidePadInGames = _settings.HidePadInGames;
        _settings.TriggerFeel = Math.Clamp(_settings.TriggerFeel, 0, 1);
        _bridge.TriggerMotors = _settings.TriggerFeel == 1;
        _bridge.PalmTriggerFeel = _settings.PalmTriggerFeel;
        PalmTriggerFeel.IsChecked = _settings.PalmTriggerFeel;
        BodyMotorLimit.Enabled = _settings.BigMotorCeiling;
        BigMotorCeiling.IsChecked = _settings.BigMotorCeiling;
        XboxSensa.Enabled = _settings.XboxSensa;
        XboxSensaOutput.IsChecked = _settings.XboxSensa;
        (_settings.TriggerFeel == 1 ? TriggerFeelMotors : TriggerFeelClassic).IsChecked = true;
        var mix = _settings.XboxNativeMix ?? new XboxNativeMix();
        _settings.NativeHapticSource = HapticModePolicy.ResolveSource(_settings.NativeHapticSource, mix.PcmEnabled);
        _bridge.NativeAudioHaptics = _settings.NativeHapticSource == NativeHapticSource.Audio;
        (_settings.NativeHapticSource switch
        {
            NativeHapticSource.Audio => NativeSrcAudio,
            NativeHapticSource.Off => NativeSrcOff,
            _ => NativeSrcGame
        }).IsChecked = true;
        RouteRumble.IsChecked = mix.RumbleEnabled;
        RouteTriggers.IsChecked = mix.TriggersEnabled;
        // The audio mode itself is the switch; the old "Sesten gövde titreşimi" checkbox (off = the mode did nothing) is gone.
        _settings.AudioOutputEnabled = true;
        _settings.AudioSensitivityPercent = Math.Clamp(_settings.AudioSensitivityPercent, 10, 300);
        _settings.NativeGainPercent = Math.Clamp(_settings.NativeGainPercent, 10, 300);
        AudioLevelSlider.Value = _settings.AudioSensitivityPercent;
        if (!ForegroundAudioTarget.Supported(Environment.OSVersion.Version.Build))
        {
            _settings.AudioScope = AudioCaptureScope.AllSystem;
            ScopeApp.IsEnabled = NativeScopeApp.IsEnabled = false;
        }
        AudioHapticsBridge.DefaultScope = _settings.AudioScope;
        ShowAudioScope();
        (_settings.AudioProfile switch
        {
            AudioHapticProfile.Controlled => AudioProfileControlled,
            AudioHapticProfile.Balanced => AudioProfileBalanced,
            AudioHapticProfile.Dynamic => AudioProfileDynamic,
            _ => AudioProfileExisting
        }).IsChecked = true;
        XboxBassTreble.IsChecked = _settings.XboxBassTreble;
        AudioLevelShaper.StandardEnabled = _settings.AudioStandard;
        AudioLevelShaper.AutoLevelEnabled = _settings.AudioAutoLevel;
        AudioLevelShaper.HumSuppressionEnabled = _settings.AudioHumSuppression;
        AudioStandard.IsChecked = _settings.AudioStandard;
        AudioAutoLevel.IsChecked = _settings.AudioAutoLevel;
        AudioHumSuppression.IsChecked = _settings.AudioHumSuppression;
        AudioAutoLevel.IsEnabled = AudioHumSuppression.IsEnabled = !_settings.AudioStandard;
        SensaStereoPrototype.DirectTransientRecords = _settings.DirectTransientRecords;
        DirectTransientRecords.IsChecked = _settings.DirectTransientRecords;
        XboxPcmLevel.Value = HapticOutputLevel.Limit(mix.PcmPercent);
        XboxRumbleLevel.Value = HapticOutputLevel.Limit(mix.RumblePercent);
        NativeRumbleLevel.Value = XboxRumbleLevel.Value;
        XboxTriggerLevel.Value = Math.Clamp(mix.TriggerPercent, 0, 200);
        MatrixTriggerLevel.Value = XboxTriggerLevel.Value;
        XboxBodyMixPriority.SelectedIndex = Math.Clamp((int)mix.Priority, 0, 2);
        ApplyXboxMix();
        HhHideCheckbox.IsChecked = _settings.HidePadInGames;
        ((SensaOutputMethod)_settings.OutputMethod switch
            { SensaOutputMethod.Hybrid => MethodHybrid, SensaOutputMethod.Multiband => MethodMultiband, SensaOutputMethod.Melody => MethodMelody, _ => MethodStandard }).IsChecked = true;
        UpdateNativeSourceUi();
        AudioMelody.IsChecked = _settings.OutputMethod == (int)SensaOutputMethod.Melody;
        NativeMelody.IsChecked = _settings.OutputMethod == (int)SensaOutputMethod.Melody;
        ControllerFocusGuard.FallbackEnabled = _settings.XboxRumbleFallback;
        VirtualDualSenseBridge.StrictHide = _settings.XboxStrictHide;
        XboxStrictHide.IsChecked = _settings.XboxStrictHide;
        OutputMatrix.SeriesProfile = _settings.XboxSeriesProfile;
        SeriesTypeCombo.ItemsSource = OutputMatrix.SeriesPadTypes;
        SeriesTypeCombo.SelectedValue = OutputMatrix.SeriesProfile;
        AudioRumbleFallback.IsChecked = NativeRumbleFallback.IsChecked = _settings.XboxRumbleFallback;
        UpdateOutputMethodStatus();
        AudioHapticsBridge.SyncDelaySetting = _settings.AudioSyncDelayMs;

        try { using var self = Process.GetCurrentProcess(); _originalPriority = self.PriorityClass; }
        catch (Exception ex) { DiagnosticsService.Error("Priority lookup", ex); }

        SelectLevelPreset(_settings.OutputLevelPercent);
        (_settings.AudioSyncDelayMs switch { < 0 => SyncAuto, 0 => Sync0, <= 150 => Sync150, <= 300 => Sync300, _ => Sync450 }).IsChecked = true;
        UpdateAudioSyncStatus();
        DeviceSlotCombo.SelectedIndex = _settings.PreferredXInputSlot is >= -1 and <= 3
            ? _settings.PreferredXInputSlot + 1 : 0;
        AutostartCheckbox.IsChecked = StartupService.IsEnabled;
        _ = Task.Run(LoginBridgeTask.IsInstalled).ContinueWith(t => Dispatcher.Invoke(() => LoginBridgeCheckbox.IsChecked = t.Result),
            TaskContinuationOptions.OnlyOnRanToCompletion);
        VersionText.Text = "v" + UpdateService.InstalledVersion;
        GipSensaTransport.Shared.TryOpen();
        InitializeRgbUi();
        InitializeShortcutsUi();
        InitializeTray();

        var startupArgs = Environment.GetCommandLineArgs();
        // Elevated restart (task or UAC): the selected output starts here. Older builds' Xbox-bridge argument too.
        bool elevatedStart = VirtualDualSenseBridge.IsElevated &&
            (startupArgs.Contains(App.StartVirtualDualSenseArg, StringComparer.OrdinalIgnoreCase) ||
             startupArgs.Contains(App.StartXboxAudioBridgeArg, StringComparer.OrdinalIgnoreCase));

        // Which controller the game sees + feature rows; settings from before the selector map once from the old mode.
        if (_settings.Output is not { } savedOutput)
        {
            var legacyMix = _settings.XboxNativeMix ?? new XboxNativeMix();
            (savedOutput, _settings.Features) = OutputMatrix.FromLegacy(_settings.Mode, _settings.NativeHapticSource, legacyMix.RumbleEnabled, legacyMix.TriggersEnabled);
            _settings.Output = savedOutput;
            DiagnosticsService.Info($"Output selector: settings migrated from mode {_settings.Mode} → {savedOutput} ({_settings.Features}).");
        }
        _output = savedOutput;
        _features = OutputMatrix.Normalize(_output, _settings.Features);
        ApplyOutputToControls(initial: true);
        _initialized = true;
        if (elevatedStart && _output == GameOutput.DualSense)
            Dispatcher.BeginInvoke(new Action(async () => { await StartVirtualBridgeAsync(); }));
        else if (elevatedStart)
            Dispatcher.BeginInvoke(new Action(async () => { await EnsureModeRunningAsync(); }));

        if (!_settings.GuideDone && !elevatedStart) Dispatcher.BeginInvoke(new Action(ShowGuide), System.Windows.Threading.DispatcherPriority.Loaded);
        ShowFeelResults();
        _timer.Tick += Timer_Tick;
        _padTimer.Tick += PadTimer_Tick;
        _padTimer.Start();
        _timer.Start();
        RefreshStatus();
        DiagnosticsService.Info("Application opened; selected mode " + _settings.Mode + " runs automatically.");
    }

    // ───────────────────────── tray ─────────────────────────

    private void InitializeTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("RW3 Pro Haptics • Aç", null, (_, _) => Dispatcher.Invoke(RestoreWindow));
        menu.Items.Add(new Forms.ToolStripSeparator());
        // Which controller the game sees (same as the main page selector), plus the palm sound switch.
        foreach (var output in OutputMatrix.Outputs)
        {
            var item = new Forms.ToolStripMenuItem(OutputMatrix.Label(output), null,
                (_, _) => Dispatcher.Invoke(() => SetOutput(output, OutputMatrix.OnSelect(output, _features)))) { Tag = output };
            _outputMenus.Add(item);
            menu.Items.Add(item);
        }
        _palmMenu = new Forms.ToolStripMenuItem("   " + OutputMatrix.Label(OutputFeature.PalmAudio), null,
            (_, _) => Dispatcher.Invoke(() => ClickFeature(OutputFeature.PalmAudio, null)));
        menu.Items.Add(_palmMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Çıkış", null, (_, _) => Dispatcher.Invoke(ExitCompletely));
        using var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/App.ico")).Stream;
        using var embeddedIcon = new System.Drawing.Icon(iconStream);
        _trayIcon = (System.Drawing.Icon)embeddedIcon.Clone();
        _tray = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "RW3 Pro Haptics",
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreWindow));
    }

    // ───────────────────────── window lifecycle ─────────────────────────

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RegisterWindowHotkeys();
        await RefreshChecksAsync();
        await RefreshBatteryAsync();
        try
        {
            await RefreshChannelEndpointsAsync();
            ChannelMicCombo.ItemsSource = await Task.Run(ChannelLabRunner.Microphones);
            ChannelMicCombo.SelectedIndex = -1; // Require an explicit microphone choice, never guess a streaming device.
        }
        catch (Exception ex) { ChannelStatus.Text = "Mikrofon listesi okunamadı: " + ex.Message; }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_realExit) return;
        e.Cancel = true;
        Hide();
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) Hide();
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void ExitCompletely()
    {
        _realExit = true;
        _timer.Stop();
        _testCancel?.Cancel();
        while (_starting) await Task.Delay(25);
        StopAll();
        await Task.Yield();
        _bridge.Dispose();
        _rumble.Dispose();
        _performance.Dispose();
        DiagnosticsService.Info("Application exit; motors stopped.");
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose(); _trayIcon = null;
        System.Windows.Application.Current.Shutdown();
    }

    public void RecoverFromUnexpectedError(Exception failure)
    {
        try { StopAll(); } catch { }
        _lastErrorNoted = "Beklenmeyen hata: " + failure.Message;
        try { RefreshStatus(); } catch { }
    }

    // ───────────────────────── tabs ─────────────────────────

    private async void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (GeneralPage == null) return;
        GeneralPage.Visibility = TabGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RgbPage.Visibility = TabRgb.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsPage.Visibility = TabShortcuts.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TestPage.Visibility = TabTest.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = TabSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (TabGeneral.IsChecked == true && _initialized) await RefreshChecksAsync();
        if (TabRgb.IsChecked == true && _initialized)
        {
            GipSensaTransport.Shared.TryOpen();
            UpdateRgbPreviewUi();
        }
        if (TabShortcuts.IsChecked == true && _initialized) RefreshUserShortcutsList();
        if (TabSettings.IsChecked == true && _initialized) { RefreshDirectModeStatus(); await RefreshVirtualControllerAsync(); }
    }

    // ───────────────────────── Ayarlar: virtual DualSense (HIDMaestro) ─────────────────────────

    private bool _vcBusy;

    /// <summary>First pick of the native mode without the UAC-free task: one explanation, one UAC prompt,
    /// then the bridge starts through the task (and does so without prompts from then on).</summary>
    private async Task<bool> OfferBridgeSetupAsync()
    {
        var answer = System.Windows.MessageBox.Show(
            "'DualSense oyunları' modu için sanal DualSense köprüsü yönetici izniyle çalışır." + Environment.NewLine + Environment.NewLine +
            "Şimdi bir kez izin verirsen köprü bundan sonra bu modu seçtiğinde ve uygulama açıldığında sormadan başlar " +
            "(Windows zamanlanmış görevi; Ayarlar → Sanal DualSense'ten kapatabilirsin).",
            "DualSense oyunları", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (answer != MessageBoxResult.OK) return false;
        var (_, msg) = await VirtualControllerSetup.RunElevatedAsync(ElevatedLaunchTask.InstallArg);
        DiagnosticsService.Info("Bridge task setup from mode pick: " + msg);
        return RestartElevated(App.StartVirtualDualSenseArg);
    }

    private async Task RefreshBridgeTaskAsync()
    {
        if (VcTaskText == null) return;
        var t = await Task.Run(() => ElevatedLaunchTask.Query());
        VcTaskText.Text = t switch
        {
            ElevatedLaunchTask.TaskState.Ready => "UAC'siz başlatma: ✓ açık (köprü izin sormadan başlar).",
            ElevatedLaunchTask.TaskState.OtherExe => "UAC'siz başlatma: başka bir derleme için kurulu; bu sürüm için yeniden etkinleştir.",
            _ => "UAC'siz başlatma: kapalı (her başlatmada Windows izin sorar)."
        };
        VcTaskBtn.Content = t == ElevatedLaunchTask.TaskState.Ready ? "Kapat" : "Etkinleştir";
        VcTaskBtn.Tag = t;
        VcTaskBtn.IsEnabled = !_vcBusy;
    }

    private async void VcTask_Click(object sender, RoutedEventArgs e)
    {
        if (_vcBusy) return;
        bool remove = VcTaskBtn.Tag is ElevatedLaunchTask.TaskState.Ready;
        _vcBusy = true; VcTaskBtn.IsEnabled = false;
        VcTaskText.Text = (remove ? "Kapatılıyor" : "Etkinleştiriliyor") + " (Windows bir kez yönetici izni isteyecek)…";
        try
        {
            var (_, msg) = await VirtualControllerSetup.RunElevatedAsync(remove ? ElevatedLaunchTask.UninstallArg : ElevatedLaunchTask.InstallArg);
            DiagnosticsService.Info("Bridge task " + (remove ? "removed" : "installed") + ": " + msg);
        }
        catch (Exception ex) { NoteError("Bridge task", ex); }
        _vcBusy = false;
        await RefreshBridgeTaskAsync();
    }

    private async Task RefreshVirtualControllerAsync(string? lastAction = null)
    {
        await RefreshBridgeTaskAsync();
        var st = await Task.Run(VirtualControllerSetup.Query);
        VcDriverText.Text = !st.SdkPresent ? "SDK: bu derlemede yok (tools/get-hidmaestro.ps1)" :
            "HIDMaestro " + st.SdkVersion + ": sürücü " + (st.DriverInstalled ? "✓" : "✗ kurulu değil") +
            " • USB/IP (titreşim sesi) " + (st.UsbipAvailable ? "✓" : "✗ yok") +
            (st.Error != null ? " — " + st.Error : "");
        var t = st.LastSelfTest;
        VcSelfTestText.Text = (lastAction != null ? lastAction + Environment.NewLine : "") +
            (t == null ? "Sağlık testi: henüz yapılmadı." : "Son sağlık testi (" + t.At.ToString("dd.MM HH:mm") + "): " + (t.Ok ? "✓ " : "✗ ") + t.Summary);
        bool healthy = st.Ready && t?.Ok == true;
        VcBadgeText.Text = !st.SdkPresent ? "SDK yok" : healthy ? "Sağlıklı" : st.Ready ? "Kurulu • test bekliyor" : st.DriverInstalled ? "Eksik kurulum" : "Kurulu değil";
        VcBadge.Background = new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(
            healthy ? "#1D4D38" : st.Ready ? "#3A2A10" : "#4D1D1D"));
        VcInstallBtn.Content = st.Ready ? "Yeniden kur" : "Kur";
        VcInstallBtn.IsEnabled = st.SdkPresent && !_vcBusy;
        VcTestBtn.IsEnabled = st.Ready && !_vcBusy;
        VcUninstallBtn.IsEnabled = st.SdkPresent && (st.DriverInstalled || st.UsbipAvailable) && !_vcBusy;
        await RefreshHidHideAsync();
        await RefreshPadModeAsync();
        UpdateBridgeStatus();
    }

    // Controller mode: PC (Sensa) or Xbox (impulse-trigger motors). PC → Xbox by software, back by key combo.
    private bool _padModeBusy;

    private async Task RefreshPadModeAsync(string? note = null)
    {
        if (PadModeText == null) return;
        var m = await Task.Run(WolverineModeControl.Detect);
        ApplyPadModeOptions(m);
        PadModeText.Text = (note != null ? note + Environment.NewLine : "") + m switch
        {
            WolverineControllerMode.Pc => "PC modu: avuçlarda Sensa HD titreşim; DualSense tetik efektleri gövde motorlarında. Tetiklerin içinde hissetmek için Xbox moduna geç.",
            WolverineControllerMode.Xbox => XboxSensa.Enabled
                ? "Xbox modu: avuçlarda Sensa (Razer GIP kanalı) + tetik motorları; DualSense tetik efektleri tetiklerin içinde, titreşim sesi avuçlarda. " + WolverineModeControl.PcComboHint
                : "Xbox modu ('Xbox modunda Sensa' kapalı): tetik efektleri tetik motorlarında, titreşim sesi gövde motorlarında. " + WolverineModeControl.PcComboHint,
            _ => "Kol bulunamadı (kablo ya da alıcıyla bağlı ve açık olmalı)."
        };
        PadModeXboxBtn.IsEnabled = m == WolverineControllerMode.Pc && !_padModeBusy;
    }

    private async void PadModeRefresh_Click(object sender, RoutedEventArgs e) => await RefreshPadModeAsync();

    // ───────────────────────── first-start guide ─────────────────────────
    // One question for someone who does not want to tinker: how will you use the controller? Each answer sets the
    // best defaults for it (and nothing else), so the app works without visiting the other pages.

    private void ShowGuide_Click(object sender, RoutedEventArgs e) => ShowGuide();

    private void ShowGuide()
    {
        TabGeneral.IsChecked = true;
        GuidePadText.Text = _padMode switch
        {
            WolverineControllerMode.Xbox => "Kolun Xbox modunda bağlı: avuçlar ve tetik içi motorlar kullanılabilir.",
            WolverineControllerMode.Pc => "Kolun PC modunda bağlı: avuçlarda titreşim çalışır. Tetiklerin içinde de hissetmek istersen sonra Ayarlar → Xbox moduna geç.",
            _ => "Kol şu an görünmüyor; USB kabloyla ya da alıcıyla bağlayıp aç. Seçimini şimdi yapabilirsin."
        };
        GuideAutostart.IsChecked = true;
        GuidePanel.Visibility = Visibility.Visible;
        GuideAudioBtn.Focus();
    }

    private void GuideChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string choice }) return;
        GuidePanel.Visibility = Visibility.Collapsed;
        _settings.GuideDone = true;
        if (choice == "Audio")
        {
            // Audio as it is (DSX-like), the sound's own level, every sound: works with every game.
            AudioStandard.IsChecked = true;
            AudioLevelSlider.Value = 100;
            AudioMelody.IsChecked = true;   // bass + melody; loud hits still punch (per-hand fallback)
            SetOutput(GameOutput.Physical, OutputFeature.PalmAudio);
        }
        else if (choice == "Native")   // the game's own haptics and trigger effects, with its rumble on the body motors
            SetOutput(GameOutput.DualSense, OutputMatrix.Defaults(GameOutput.DualSense));
        else SetOutput(GameOutput.Physical, OutputFeature.None);
        if (GuideAutostart.IsChecked == true && !StartupService.IsEnabled)
        {
            try { StartupService.SetEnabled(true); AutostartCheckbox.IsChecked = true; }
            catch (Exception ex) { NoteError("Autostart", ex); }
        }
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Başlangıç rehberi", ex); }
        DiagnosticsService.Info("First-start guide: " + choice + ", autostart " + StartupService.IsEnabled + ".");
        RefreshStatus();
    }

    // Xbox-only audio option: bass → heavy motor, treble → light motor. Usable and effective only while the
    // controller is detected in Xbox mode, so a saved choice can never act in PC mode (Sensa palms there).
    private WolverineControllerMode _padMode = WolverineControllerMode.NotFound;

    private void ApplyPadModeOptions(WolverineControllerMode m)
    {
        bool padChanged = _padMode != m;
        _padMode = m;
        if (padChanged && _initialized) BuildMatrix();   // pad-mode note and warning follow PC ↔ Xbox
        bool xbox = m == WolverineControllerMode.Xbox;
        XboxBassTreble.IsEnabled = xbox && !XboxSensa.Enabled;
        XboxBodyEnvelope.Preferred = xbox && _settings.XboxBassTreble ? XboxMotorSplit.BassTreble : XboxMotorSplit.Stereo;
        XboxBassTrebleHint.Text = xbox && XboxSensa.Enabled
            ? "Xbox modunda ses avuçlara (Sensa) gidiyor; bu seçenek yalnız 'Xbox modunda Sensa' kapalıyken gövde motorlarını böler."
            : xbox
            ? (_settings.XboxBassTreble
                ? "Açık: bas (< 120 Hz) büyük/ağır motorda, tiz (> 300 Hz) küçük motorda. Sol/sağ yön yok."
                : "Kapalı: sol motor sol kanalı, sağ motor sağ kanalı izler (sol/sağ yön).")
            : "Yalnız kol Xbox modundayken seçilebilir" + (_settings.XboxBassTreble ? " (kayıtlı seçim PC modunda uygulanmaz)." : ".");
    }

    private async Task RefreshPadOptionsAsync()
    {
        try { ApplyPadModeOptions(await Task.Run(WolverineModeControl.Detect)); }
        catch (Exception ex) { NoteError("Kol modu", ex); }
    }

    private void DirectTransientRecords_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.DirectTransientRecords = DirectTransientRecords.IsChecked == true;
        SensaStereoPrototype.DirectTransientRecords = _settings.DirectTransientRecords;   // read every frame: applies live
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Darbe kaydı", ex); }
    }

    private void AudioShaping_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.AudioStandard = AudioStandard.IsChecked == true;
        _settings.AudioAutoLevel = AudioAutoLevel.IsChecked == true;
        _settings.AudioHumSuppression = AudioHumSuppression.IsChecked == true;
        AudioAutoLevel.IsEnabled = AudioHumSuppression.IsEnabled = !_settings.AudioStandard;
        AudioLevelShaper.StandardEnabled = _settings.AudioStandard;            // read per block: applies live
        AudioLevelShaper.AutoLevelEnabled = _settings.AudioAutoLevel;
        AudioLevelShaper.HumSuppressionEnabled = _settings.AudioHumSuppression;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Ses seviyesi", ex); }
        DiagnosticsService.Info($"Audio level shaping: standard {_settings.AudioStandard}, auto level {_settings.AudioAutoLevel}, hum suppression {_settings.AudioHumSuppression}.");
    }

    private void XboxBassTreble_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.XboxBassTreble = XboxBassTreble.IsChecked == true;
        ApplyPadModeOptions(_padMode);
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Xbox bas/tiz", ex); }
        DiagnosticsService.Info("Xbox bass/treble split: " + _settings.XboxBassTreble + " (effective " + XboxBodyEnvelope.Preferred + ").");
    }

    private void XboxSensa_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.XboxSensa = XboxSensaOutput.IsChecked == true;
        XboxSensa.Enabled = _settings.XboxSensa;   // the engine drops or picks up the GIP route within ~1 s
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Xbox modu Sensa", ex); }
        ApplyPadModeOptions(_padMode);
        // Audio mode picks its output (palms or body) when it starts: restart it so the new choice applies.
        if (ModeAudio.IsChecked == true && _run == RunState.Audio) { _orch.StopOutputs(); _orch.ResetRetry(); _ = EnsureModeRunningAsync(); }
        DiagnosticsService.Info("Xbox-mode Sensa (palms + trigger motors over GIP): " + _settings.XboxSensa + ".");
    }

    private void BigMotorCeiling_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.BigMotorCeiling = BigMotorCeiling.IsChecked == true;
        BodyMotorLimit.Enabled = _settings.BigMotorCeiling;   // read at every motor write: applies live
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Büyük motor sınırı", ex); }
        DiagnosticsService.Info("Big body motor ceiling: " + _settings.BigMotorCeiling + ".");
    }

    private void PalmTriggerFeel_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.PalmTriggerFeel = PalmTriggerFeel.IsChecked == true;
        _bridge.PalmTriggerFeel = _settings.PalmTriggerFeel;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Avuç tetik hissi", ex); }
        DiagnosticsService.Info("Trigger effects in PC mode: " + (_settings.PalmTriggerFeel ? "palms (Sensa)" : "body motors") + ".");
    }

    private void TriggerFeel_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not RadioButton { Tag: string tag }) return;
        _settings.TriggerFeel = int.Parse(tag);
        _bridge.TriggerMotors = _settings.TriggerFeel == 1;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Trigger feel", ex); }
        DiagnosticsService.Info("Trigger effects in Xbox mode: " + (_settings.TriggerFeel == 1 ? "trigger motors + haptics" : "classic (body motors)") + ".");
    }

    private void ApplyXboxMix()
    {
        var source = _settings.NativeHapticSource ?? NativeHapticSource.Game;
        _settings.XboxNativeMix = new((int)XboxPcmLevel.Value, (int)XboxRumbleLevel.Value,
            (int)XboxTriggerLevel.Value, (XboxBodyPriority)XboxBodyMixPriority.SelectedIndex,
            source == NativeHapticSource.Game, RouteRumble.IsChecked == true, RouteTriggers.IsChecked == true);
        _bridge.XboxMix = _settings.XboxNativeMix;
        XboxAudioGameBridge.RumblePercent = _settings.XboxNativeMix.RumblePercent;   // virtual Xbox / PS4 pads
        XboxAudioGameBridge.TriggerPercent = _settings.XboxNativeMix.TriggerPercent;
    }

    private bool _updatingNativeLevel;

    /// <summary>Native panel: the level slider follows the chosen haptic source (game HD → native gain, sound → the
    /// audio level shared with the audio mode), and the hint says what the choice does on this controller.</summary>
    private void UpdateNativeSourceUi()
    {
        var source = _settings.NativeHapticSource ?? NativeHapticSource.Game;
        _updatingNativeLevel = true;
        try
        {
            NativeLevelRow.Visibility = source == NativeHapticSource.Off ? Visibility.Collapsed : Visibility.Visible;
            NativeScopeRow.Visibility = source == NativeHapticSource.Audio ? Visibility.Visible : Visibility.Collapsed;
            NativeLevelLabel.Text = source == NativeHapticSource.Audio ? "Ses titreşim seviyesi" : "Haptik seviyesi";
            NativeLevelSlider.Value = source == NativeHapticSource.Audio ? _settings.AudioSensitivityPercent : _settings.NativeGainPercent;
        }
        finally { _updatingNativeLevel = false; }
        bool xbox = _padMode == WolverineControllerMode.Xbox;
        NativeSourceHint.Text = source switch
        {
            NativeHapticSource.Audio => "Oyunun sesi avuçlarda titreşir (DSX'teki ses→haptik gibi); tetik efektleri ve oyunun titreşimi DualSense gibi çalışmaya devam eder. " +
                                        (xbox && !XboxSensa.Enabled ? "Xbox modunda 'Xbox modunda Sensa' açık olmalı." : "Seviye, Sesten titreşim modundakiyle aynıdır."),
            NativeHapticSource.Off => "Avuçlar titreşmez. Oyunun tetik efektleri ve normal titreşimi aşağıdaki seçimlere göre çalışır.",
            _ => "Oyunun DualSense'e gönderdiği HD haptik avuçlarda çalar. Oyun HD haptik göndermiyorsa 'Oyun sesinden'i seç."
        };
    }

    private void NativeSource_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out NativeHapticSource source)) return;
        if (!_initialized || _applyingOutput) return;
        if (_settings.NativeHapticSource == source) return;
        _settings.NativeHapticSource = source;
        ApplyXboxMix();
        _bridge.NativeAudioHaptics = source == NativeHapticSource.Audio;   // live while the virtual bridge runs
        UpdateNativeSourceUi();
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Haptik kaynağı", ex); }
        DiagnosticsService.Info("Native haptic source: " + source + ".");
        // A USB DualSense only gives game HD haptics; other sources need the virtual bridge: restart when that changes.
        if (SelectedMode == HapticMode.Native && _run == RunState.Native && !_bridge.IsVirtualDualSenseRunning)
        {
            StopAll();
            _nextAutoStartTick = 0;
            _ = EnsureModeRunningAsync();
        }
        else if (SelectedMode == HapticMode.Native && _run == RunState.Off) { _nextAutoStartTick = 0; _ = EnsureModeRunningAsync(); }
        RefreshStatus();
    }

    private bool _showingScope;

    private void ShowAudioScope()
    {
        _showingScope = true;
        try
        {
            bool app = _settings.AudioScope == AudioCaptureScope.ForegroundApp;
            (app ? ScopeApp : ScopeAll).IsChecked = true;
            (app ? NativeScopeApp : NativeScopeAll).IsChecked = true;
        }
        finally { _showingScope = false; }
    }

    /// <summary>"Hangi ses titreşsin?": all system sound or only the foreground app. One setting, shown in the audio
    /// panel and under the native "Oyun sesinden" source. A running capture restarts with the new scope.</summary>
    private void AudioScope_Checked(object sender, RoutedEventArgs e)
    {
        if (_showingScope || !_initialized || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out AudioCaptureScope scope)) return;
        if (_settings.AudioScope == scope) return;
        _settings.AudioScope = scope;
        AudioHapticsBridge.DefaultScope = scope;
        ShowAudioScope();
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Ses kaynağı", ex); }
        DiagnosticsService.Info("Audio haptics scope: " + scope + ".");
        if (SelectedMode == HapticMode.Audio && _run == RunState.Audio && !_busy)
        {
            StopAll();
            _nextAutoStartTick = 0;
            _ = EnsureModeRunningAsync();
        }
        else if (SelectedMode == HapticMode.Native && _bridge.NativeAudioHaptics)
        {
            _bridge.NativeAudioHaptics = false;   // restart the sound capture with the new scope
            _bridge.NativeAudioHaptics = true;
        }
        RefreshStatus();
    }

    private void SetAudioLevel(int percent)
    {
        percent = Math.Clamp(percent, 10, 300);
        if (_settings.AudioSensitivityPercent == percent) return;
        _settings.AudioSensitivityPercent = percent;
        _bridge.AudioSensitivityPercent = percent;   // Sensa feature gain + body motor gain, live
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Ses titreşim seviyesi", ex); }
    }

    private void AudioLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized) return;
        SetAudioLevel((int)e.NewValue);
        if (_settings.NativeHapticSource == NativeHapticSource.Audio) UpdateNativeSourceUi();
    }

    private void NativeLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _updatingNativeLevel) return;
        int value = (int)e.NewValue;
        if (_settings.NativeHapticSource == NativeHapticSource.Audio)
        {
            SetAudioLevel(value);
            AudioLevelSlider.Value = _settings.AudioSensitivityPercent;
            return;
        }
        _settings.NativeGainPercent = Math.Clamp(value, 10, 300);
        _bridge.SourceGainPercent = _settings.NativeGainPercent;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Haptik seviyesi", ex); }
    }

    /// <summary>The DualSense panel's rumble slider is the same setting as Gelişmiş → motor mix → Rumble.</summary>
    private void NativeRumbleLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || XboxRumbleLevel.Value == e.NewValue) return;
        XboxRumbleLevel.Value = e.NewValue;   // XboxMix_Changed applies and saves it
    }

    private void MatrixTriggerLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || XboxTriggerLevel.Value == e.NewValue) return;
        XboxTriggerLevel.Value = e.NewValue;   // XboxMix_Changed applies and saves it
    }

    private void XboxMix_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        if (NativeRumbleLevel.Value != XboxRumbleLevel.Value) NativeRumbleLevel.Value = XboxRumbleLevel.Value;
        if (MatrixTriggerLevel.Value != XboxTriggerLevel.Value) MatrixTriggerLevel.Value = XboxTriggerLevel.Value;
        ApplyXboxMix();
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Xbox Native mix", ex); }
    }

    private void AudioProfile_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out AudioHapticProfile profile)) return;
        _settings.AudioProfile = profile;
        AudioProfileHint.Text = profile switch
        {
            AudioHapticProfile.Controlled => "30–130 Hz · %70. Derin bas odaklı. Konuşma ağırlıklı veya rekabetçi oyunlarda dene.",
            AudioHapticProfile.Balanced => "30–150 Hz · %70. Biraz daha geniş bas tepkisi. Hikâyeli oyunlar ve genel kullanım için.",
            AudioHapticProfile.Dynamic => "30–100 Hz · %30 + 100–200 Hz · %10. İki bantlı, daha hafif karışım. Müzik ve aksiyon sahnelerinde dene.",
            _ => "Ek profil filtresi kapalı. Mevcut ses işleme davranışını kullanır."
        };
        if (!_initialized) return;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Ses profili", ex); }
        if (SelectedMode != HapticMode.Audio) return;
        if (_run == RunState.Audio && !_busy) StopAll();
        _nextAutoStartTick = 0;
        _ = EnsureModeRunningAsync();
    }

    private void RouteSource_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _applyingOutput) return;
        ApplyXboxMix();   // applies live to a running virtual DualSense
        if (SelectedMode == HapticMode.Native && !_bridge.IsVirtualDualSenseRunning)
        {
            if (_run != RunState.Off) StopAll();
            _nextAutoStartTick = 0;
            _ = EnsureModeRunningAsync();
        }
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Titreşim kaynakları", ex); }
        RefreshStatus();
    }

    private async void PadModeXbox_Click(object sender, RoutedEventArgs e)
    {
        if (_padModeBusy) return;
        _padModeBusy = true;
        PadModeXboxBtn.IsEnabled = false;
        PadModeText.Text = "Xbox moduna geçiliyor (kol bir an bağlantıyı kesip yeniden bağlanır)…";
        string note;
        try
        {
            var (ok, msg) = await WolverineModeControl.SwitchToXboxAsync();
            note = msg;
            DiagnosticsService.Info("Controller mode switch to Xbox: " + (ok ? "ok" : "failed") + " - " + msg);
        }
        catch (Exception ex) { NoteError("Mode switch", ex); note = "Hata: " + ex.Message; }
        _padModeBusy = false;
        await RefreshPadModeAsync(note);
    }

    // HidHide: hides the physical Xbox pad from games while the virtual DualSense runs.
    private async Task RefreshHidHideAsync()
    {
        var h = await Task.Run(HidHideControl.Query);
        // A running virtual Xbox / PS4 pad owns the hide too (2026-11-22: this check restored it mid-game and the game
        // saw the real Wolverine again).
        bool running = _bridge.IsVirtualDualSenseRunning || XboxAudioGameBridge.OwnsHide;
        // Left over from a crash: undo it now when we can (elevated), else offer the button.
        if (h.RestorePending && !running && VirtualDualSenseBridge.IsElevated)
        {
            try { DiagnosticsService.Info("HidHide: " + await Task.Run(HidHideControl.Restore)); } catch (Exception ex) { NoteError("HidHide restore", ex); }
            h = await Task.Run(HidHideControl.Query);
        }
        HhText.Text = !h.Installed ? "HidHide: ✗ kurulu değil — oyun Xbox kolunu da görür (çift giriş)."
            : "HidHide " + h.Version + ": " + (h.Ready ? "✓ kurulu" : "✗ eksik (" + (h.CliPath == null ? "CLI yok" : "filtre yok") + ")") +
              " • Xbox kolu " + (h.PadNodes == 0 ? "bulunamadı" : h.PadNodesHidden == h.PadNodes && h.CloakOn == true ? "oyundan gizli" : "oyuna görünür") +
              (h.Error != null ? " — " + h.Error : "");
        HhInstallBtn.Visibility = h.Installed ? Visibility.Collapsed : Visibility.Visible;
        HhRestoreBtn.Visibility = h.RestorePending && !running ? Visibility.Visible : Visibility.Collapsed;
        HhHideCheckbox.IsEnabled = h.Ready;
    }

    private void HhHide_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.HidePadInGames = HhHideCheckbox.IsChecked == true;
        _bridge.HidePadInGames = _settings.HidePadInGames;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("HidHide setting", ex); }
        DiagnosticsService.Info("Hide Xbox pad in games while bridging: " + _settings.HidePadInGames + " (applies on next bridge start).");
    }

    private void HhInstall_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(HidHideControl.DownloadUrl) { UseShellExecute = true }); }
        catch (Exception ex) { NoteError("HidHide download page", ex); }
        HhText.Text = "Resmî HidHide sayfası açıldı. Kurulumdan sonra Windows'u yeniden başlat.";
    }

    private async void HhRestore_Click(object sender, RoutedEventArgs e)
    {
        HhRestoreBtn.IsEnabled = false;
        try
        {
            string msg = VirtualDualSenseBridge.IsElevated ? HidHideControl.Restore()
                : (await VirtualControllerSetup.RunElevatedAsync(VirtualControllerSetup.HidHideRestoreArg)).Message;
            DiagnosticsService.Info("HidHide: " + msg);
        }
        catch (Exception ex) { NoteError("HidHide restore", ex); }
        HhRestoreBtn.IsEnabled = true;
        await RefreshHidHideAsync();
    }

    private async Task RunVirtualControllerStepAsync(string arg, string working)
    {
        if (_vcBusy) return;
        _vcBusy = true;
        VcInstallBtn.IsEnabled = VcTestBtn.IsEnabled = VcUninstallBtn.IsEnabled = false;
        VcSelfTestText.Text = working + " (Windows yönetici izni isteyecek)…";
        string result;
        try { var (_, msg) = await VirtualControllerSetup.RunElevatedAsync(arg); result = msg; }
        catch (Exception ex) { NoteError("HIDMaestro " + arg, ex); result = "Hata: " + ex.Message; }
        _vcBusy = false;
        await RefreshVirtualControllerAsync(result);
    }

    private async void VcInstall_Click(object sender, RoutedEventArgs e)
    {
        await RunVirtualControllerStepAsync(VirtualControllerSetup.InstallArg, "Kuruluyor");
        if (VirtualControllerSetup.Query().Ready)
            await RunVirtualControllerStepAsync(VirtualControllerSetup.SelfTestArg, "Kurulum tamam, sağlık testi yapılıyor");
    }

    private async void VcBridge_Click(object sender, RoutedEventArgs e)
    {
        if (_bridge.IsVirtualDualSenseRunning)
        {
            _bridge.StopVirtualDualSense();
            _bridge.Stop();
            _run = RunState.Off;
            _nextAutoStartTick = long.MaxValue;   // stopped by the user: no automatic restart until the mode is re-selected
            UpdateBridgeStatus();
            return;
        }
        if (!VirtualDualSenseBridge.IsElevated)
        {
            if (!RestartElevated(App.StartVirtualDualSenseArg))
                VcBridgeText.Text = "Yönetici izni verilmedi.";
            return;
        }
        await StartVirtualBridgeAsync();
    }

    private bool RestartElevated(string argument)
    {
        if (argument == App.StartVirtualDualSenseArg && ElevatedLaunchTask.TryRun())
        {
            DiagnosticsService.Info("Virtual bridge started through the elevated task (no UAC prompt).");
            ExitCompletely();
            return true;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, argument)
            {
                UseShellExecute = true,
                Verb = "runas"
            });
            if (process == null) return false;
            ExitCompletely();
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            if (ex.NativeErrorCode != 1223) NoteError("Yönetici olarak başlatma", ex);
            return false;
        }
    }

    private async Task StartVirtualBridgeAsync()
    {
        if (_busy || _starting) return;
        _busy = true;
        try
        {
            if (_output != GameOutput.DualSense) return;   // another output was picked meanwhile
            StopAll();
            ModeNative.IsChecked = true; // trigger conversion must never run under the Audio/Normal label
            int slot = _settings.PreferredXInputSlot is >= 0 and <= 3 ? _settings.PreferredXInputSlot : -1;
            var padCreated = DateTime.Now;
            bool ok = await _bridge.StartVirtualDualSenseAsync(slot);
            if (ok) { _run = RunState.Native; _orch.CheckPadHolders(padCreated); }
        }
        catch (Exception ex) { NoteError("Virtual DualSense", ex); }
        finally { _busy = false; UpdateBridgeStatus(); }
    }

    private void UpdateBridgeStatus()
    {
        if (VcBridgeText == null) return;
        bool running = _bridge.IsVirtualDualSenseRunning;
        var (h, o, t) = _bridge.VirtualDualSenseCounters;
        VcBridgeText.Text = _bridge.VirtualDualSenseStatus + (running ? $" • titreşim blokları {h}, rapor {o}, tetik {t}\n" + _bridge.VirtualDualSenseInputCheck +
            (_bridge.VirtualDualSenseHidHideNote.Length > 0 ? "\n" + _bridge.VirtualDualSenseHidHideNote : "") : "");
    }

    // ───────────────────────── Test: the test game ─────────────────────────

    /// <summary>The installed copy (publish puts it in TestRange\), else a developer build next to the sources.</summary>
    private static string? FindTestGame()
    {
        string installed = Path.Combine(AppContext.BaseDirectory, "TestRange", "RW3TestRange.exe");
        if (File.Exists(installed)) return installed;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string dev = Path.Combine(dir.FullName, "src", "RW3TestRange", "bin", "Release", "net10.0-windows", "RW3TestRange.exe");
            if (File.Exists(dev)) return dev;
        }
        return null;
    }

    private void TestGame_Click(object sender, RoutedEventArgs e)
    {
        string? exe = FindTestGame();
        if (exe == null) { TestGameHint.Text = "Test oyunu bulunamadı (RW3'ü yeniden kur ya da tools\run-test-range.cmd)."; return; }
        try
        {
            // Through explorer: the game runs as the normal user even when RW3 is elevated, like a game the user starts.
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + exe + "\"") { UseShellExecute = true });
            TestGameHint.Text = "Test oyunu açılıyor. Oyunda '⇄ RW3'teki seçimi kullan' ile buradaki 'Oyuna görünen kol' seçimini eşle.";
            DiagnosticsService.Info("Test game started: " + exe);
        }
        catch (Exception ex) { NoteError("Test oyunu", ex); }
    }

    /// <summary>The test game straight into its PowerA-style quick test. explorer.exe cannot pass arguments, so a fresh
    /// flag file tells the game (it deletes it).</summary>
    private void TestGameQuick_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RW3TestRange");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "quick-start.flag"), DateTime.Now.ToString("O"));
        }
        catch (Exception ex) { NoteError("Hızlı test", ex); }
        TestGame_Click(sender, e);
    }

    private void TestGameReport_Click(object sender, RoutedEventArgs e)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RW3TestRange", "logs");
        var last = Directory.Exists(dir) ? new DirectoryInfo(dir).GetFiles("session-*.txt").OrderByDescending(f => f.LastWriteTime).FirstOrDefault() : null;
        if (last == null) { TestGameHint.Text = "Henüz test raporu yok: oyunu oyna, kapatınca rapor yazılır."; return; }
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + last.FullName + "\"") { UseShellExecute = true }); }
        catch (Exception ex) { NoteError("Test raporu", ex); }
    }

    private async void VcSelfTest_Click(object sender, RoutedEventArgs e) =>
        await RunVirtualControllerStepAsync(VirtualControllerSetup.SelfTestArg, "Sanal DualSense oluşturulup kontrol ediliyor");

    private async void VcUninstall_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            "HIDMaestro sürücüsü, sertifikası ve USB/IP arka ucu kaldırılsın mı?" + Environment.NewLine + "PadForge gibi başka bir program da HIDMaestro kullanıyorsa o da çalışmaz.",
            "Sanal DualSense'i kaldır", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            await RunVirtualControllerStepAsync(VirtualControllerSetup.UninstallArg, "Kaldırılıyor");
    }

    // ───────────────────────── Genel: connection checklist ─────────────────────────

    private async void RefreshChecks_Click(object sender, RoutedEventArgs e) => await RefreshChecksAsync();

    private sealed record CheckResult(WolverineControllerMode Mode, int SensaPaths, bool Synapse, VirtualControllerStatus Virtual, string? DualSenseEndpoint);

    private async Task RefreshChecksAsync()
    {
        CheckResult r = await Task.Run(() =>
        {
            var mode = WolverineModeControl.Detect();
            int sensa = mode == WolverineControllerMode.Pc ? SensaHidTransport.Candidates().Count : 0;
            bool synapse = SynapseSensaCheck.IsSynapseRunning();
            var virtualStatus = VirtualControllerSetup.Query();
            string? endpoint = null;
            try { endpoint = NativeBridgeService.FindDualSenseEndpoint()?.Name; }
            catch (Exception ex) { DiagnosticsService.Error("Endpoint check", ex); }
            return new CheckResult(mode, sensa, synapse, virtualStatus, endpoint);
        });

        ApplyPadModeOptions(r.Mode);
        // PC mode works over the cable AND the HyperSpeed dongle (both 1532:0A4C); Xbox mode is a valid mode too.
        switch (r.Mode)
        {
            case WolverineControllerMode.Pc: SetState(DotWolverine, HintWolverine, GoodBrush, "PC modunda: avuçta Sensa HD titreşim."); break;
            case WolverineControllerMode.Xbox: SetState(DotWolverine, HintWolverine, GoodBrush, XboxSensa.Enabled
                ? "Xbox modunda: avuçta Sensa (GIP) + tetik motorları."
                : "Xbox modunda: tetik motorları var; Sensa ayarı kapalı. " + WolverineModeControl.PcComboHint); break;
            default: SetState(DotWolverine, HintWolverine, BadBrush, "Bulunamadı. Kolu kablo ya da kendi alıcısıyla bağla ve aç."); break;
        }
        if (r.Mode == WolverineControllerMode.Pc)
            SetState(DotSynapse, HintSynapse, r.SensaPaths > 0 ? GoodBrush : BadBrush, r.SensaPaths > 0
                ? "Hazır: titreşim doğrudan kola yazılır, Synapse gerekmez." + (r.Synapse ? " Synapse açık: 'Audio to Haptics' kapalı olmalı." : "")
                : "Kolun Sensa arabirimi açılamadı. Kolu çıkarıp tak.");
        else if (r.Mode == WolverineControllerMode.Xbox)
            SetState(DotSynapse, HintSynapse, XboxSensa.Enabled ? GoodBrush : MutedBrush, XboxSensa.Enabled
                ? "Xbox modunda Razer'ın kanalı (GIP) üzerinden: avuçlar + tetik motorları."
                : "Kapalı: Ayarlar → 'Xbox modunda Sensa'. Kapalıyken titreşim gövde motorlarında.");
        else SetState(DotSynapse, HintSynapse, MutedBrush, "Kol bağlı değil.");
        SetState(DotSdk, HintSdk, r.Virtual.Ready ? GoodBrush : WarnBrush, r.Virtual.Ready
            ? "Kurulu. 'DualSense oyunları' modu için."
            : "Kurulu değil. Yalnız 'DualSense oyunları' için gerekir: Ayarlar → Sanal DualSense → Kur.");
        _usbDualSenseName = r.DualSenseEndpoint;
        UpdateBridgeCheck();
    }

    private string? _usbDualSenseName;

    /// <summary>"DualSense köprüsü" line: live (bridge state changes without a recheck).</summary>
    private void UpdateBridgeCheck()
    {
        if (_bridge.IsVirtualDualSenseRunning)
            SetState(DotDualSense, HintDualSense, GoodBrush, "Açık: oyunlar kolu DualSense olarak görür; Xbox kolu oyundan gizli.");
        else if (_usbDualSenseName != null && !_bridge.IsVirtualDualSenseRunning && _run == RunState.Native)
            SetState(DotDualSense, HintDualSense, GoodBrush, "USB DualSense'in haptik kanalı kullanılıyor: " + _usbDualSenseName);
        else
            SetState(DotDualSense, HintDualSense, MutedBrush, "Kapalı. 'DualSense oyunları' modu seçilince kendiliğinden açılır.");
    }

    private static void SetState(System.Windows.Shapes.Ellipse dot, TextBlock hint, Brush brush, string text)
    {
        dot.Fill = brush;
        hint.Text = text;
    }

    private static void SetCheck(System.Windows.Shapes.Ellipse dot, TextBlock hint, bool ok, string okText, string badText)
    {
        dot.Fill = ok ? GoodBrush : BadBrush;
        hint.Text = ok ? okText : badText;
    }

    // ───────────────────────── Genel: mode (auto-run) ─────────────────────────
    // Choosing a mode runs it immediately, and the saved mode runs at every app start.
    // If a source/runtime is missing, the timer retries quietly every few seconds.

    private HapticMode SelectedMode =>
        ModeAudio.IsChecked == true ? HapticMode.Audio :
        ModeNative.IsChecked == true ? HapticMode.Native : HapticMode.Normal;

    private bool _starting => _orch.Starting;
    private WolverineMode _audioRoute => _orch.AudioRoute;
    private AudioHapticsBridge? _xboxAudio => _orch.XboxAudio;
    private XboxAudioGameBridge? _combinedXbox => _orch.CombinedXbox;
    private long _nextAutoStartTick { get => _orch.NextAutoStartTick; set => _orch.NextAutoStartTick = value; }
    private string? _nativeWaitNote => _orch.NativeWaitNote;
    private bool UseXboxGameBridge => _orch.UseXboxGameBridge;

    // ───────────────────────── output selector + feature matrix ─────────────────────────

    private GameOutput _output = GameOutput.Physical;
    private OutputFeature _features;
    private bool _applyingOutput;
    private OutputPlan? _appliedPlan;

    private RadioButton OutputTile(GameOutput output) => output switch
    {
        GameOutput.Xbox360 => OutXbox360,
        GameOutput.XboxSeries => OutXboxSeries,
        GameOutput.DualShock4 => OutDualShock4,
        GameOutput.DualSense => OutDualSense,
        _ => OutPhysical
    };

    private void Output_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _applyingOutput || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out GameOutput output)) return;
        SetOutput(output, OutputMatrix.OnSelect(output, _features));
    }

    /// <summary>A matrix cell (or the tray's palm switch). <paramref name="column"/> = the output whose cell was clicked.</summary>
    private void ClickFeature(OutputFeature feature, GameOutput? column)
    {
        var (output, features) = OutputMatrix.Click(_output, _features, feature, column);
        SetOutput(output, features);
    }

    private void SetOutput(GameOutput output, OutputFeature features)
    {
        features = OutputMatrix.Normalize(output, features);
        if (output == _output && features == _features) { ApplyOutputToControls(); return; }
        _output = output;
        _features = features;
        _settings.Output = output;
        _settings.Features = features;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kol seçimi", ex); }
        DiagnosticsService.Info($"Output: {output}, features {features}.");
        ApplyOutputToControls();
    }

    /// <summary>Maps the selector onto the existing pipelines (OutputMatrix.Plan → the internal mode, the DualSense
    /// sources, the virtual pad) and restarts only what changed. Live changes (rumble/trigger rows of a running pad)
    /// apply without a restart.</summary>
    private void ApplyOutputToControls(bool initial = false)
    {
        var plan = OutputMatrix.Plan(_output, _features);
        var before = _appliedPlan;
        _appliedPlan = plan;
        _applyingOutput = true;
        try
        {
            OutputTile(_output).IsChecked = true;
            if (_output == GameOutput.DualSense)
            {
                _settings.NativeHapticSource = plan.Source;
                _bridge.NativeAudioHaptics = plan.Source == NativeHapticSource.Audio;   // live while the virtual bridge runs
                (plan.Source switch { NativeHapticSource.Audio => NativeSrcAudio, NativeHapticSource.Off => NativeSrcOff, _ => NativeSrcGame }).IsChecked = true;
                RouteRumble.IsChecked = plan.Rumble;
                RouteTriggers.IsChecked = plan.Triggers;
                ApplyXboxMix();   // live while the virtual bridge runs
                UpdateNativeSourceUi();
            }
        }
        finally { _applyingOutput = false; }

        var radio = plan.Mode switch { HapticMode.Audio => ModeAudio, HapticMode.Native => ModeNative, _ => ModeNormal };
        if (initial || radio.IsChecked != true) radio.IsChecked = true;   // Mode_Checked stops, saves and starts
        else if (before != null && plan.VirtualProfile != null && before.Palms != plan.Palms &&
                 before with { Palms = plan.Palms, Rumble = plan.Rumble, Triggers = plan.Triggers, SynthTriggers = plan.SynthTriggers } == plan &&
                 _orch.CombinedXbox is { IsRunning: true })
        {
            // Palms on/off on a running virtual pad: only the palm audio starts or stops. Restarting the pad here left a
            // running game (Banishers) without rumble (E-20261125-90).
            _orch.UpdateCombinedOptions();
            _ = SetPalmsOrRestartAsync(plan.Palms);
        }
        else if (before != null && (before.VirtualProfile != plan.VirtualProfile || before.Palms != plan.Palms ||
                 (plan.Mode == HapticMode.Native && _run == RunState.Native && !_bridge.IsVirtualDualSenseRunning && before != plan)))
        {
            // Another pad, palms on/off on a virtual pad, or a USB-DualSense source change: restart that pipeline.
            StopAll();
            _orch.ResetRetry();
            _ = EnsureModeRunningAsync();
        }
        else if (!_orch.UpdateCombinedOptions() && _run == RunState.Off && plan.Mode != HapticMode.Normal)
        {
            _orch.ResetRetry();
            _ = EnsureModeRunningAsync();
        }
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kol seçimi", ex); }
        BuildMatrix();
        RefreshStatus();
    }

    private static readonly Brush CellOn = new SolidColorBrush(Color.FromRgb(0x3D, 0x7B, 0xFF));
    private static readonly Brush CellCurrent = new SolidColorBrush(Color.FromRgb(0x17, 0x24, 0x43));
    private static readonly Brush CellLine = new SolidColorBrush(Color.FromRgb(0x22, 0x30, 0x4D));

    /// <summary>The feature matrix: rows = feedback, columns = outputs. The selected output's column shows on/off and
    /// toggles; another column's cell switches to that output; a row the selected output lacks switches to the closest
    /// output that has it (OutputMatrix.Click).</summary>
    private void BuildMatrix()
    {
        var g = FeatureMatrix;
        g.Children.Clear(); g.ColumnDefinitions.Clear(); g.RowDefinitions.Clear();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 150 });
        foreach (var _ in OutputMatrix.Outputs) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 92 });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < OutputMatrix.Outputs.Length; c++)
        {
            var o = OutputMatrix.Outputs[c];
            var head = new TextBlock
            {
                Text = OutputMatrix.Label(o), FontSize = 11.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                FontWeight = o == _output ? FontWeights.Bold : FontWeights.Normal,
                Foreground = o == _output ? System.Windows.Media.Brushes.White : MutedBrush, Margin = new Thickness(2, 0, 2, 4)
            };
            Grid.SetColumn(head, c + 1);
            g.Children.Add(head);
        }
        int row = 1;
        foreach (var f in OutputMatrix.Features)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 2, 8, 2) };
            label.Children.Add(new TextBlock { Text = OutputMatrix.Label(f), FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
            label.Children.Add(new TextBlock { Text = FeatureSub(f), Foreground = MutedBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            Grid.SetRow(label, row);
            g.Children.Add(label);
            for (int c = 0; c < OutputMatrix.Outputs.Length; c++)
            {
                var o = OutputMatrix.Outputs[c];
                var cell = MatrixCellFor(o, f);
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, c + 1);
                g.Children.Add(cell);
            }
            row++;
        }
        OutputHint.Text = OutputMatrix.Describe(_output);
        SeriesTypeRow.Visibility = _output == GameOutput.XboxSeries ? Visibility.Visible : Visibility.Collapsed;
        ShowOutputWarning();
        // Level sliders for the game's feedback rows that RW3 drives (not "by the game" on the Wolverine itself).
        bool rumbleRow = _features.HasFlag(OutputFeature.GameRumble) && OutputMatrix.Support(_output, OutputFeature.GameRumble) == FeatureSupport.Yes;
        // the trigger level also scales RW3's own trigger vibration (synth triggers), see XboxAudioGameBridge TriggerPercent
        bool triggerRow = (_features.HasFlag(OutputFeature.GameTriggers) && OutputMatrix.Support(_output, OutputFeature.GameTriggers) == FeatureSupport.Yes)
            || (_features.HasFlag(OutputFeature.SynthTriggers) && OutputMatrix.Support(_output, OutputFeature.SynthTriggers) == FeatureSupport.Yes);
        RumbleLevelRow.Visibility = rumbleRow ? Visibility.Visible : Visibility.Collapsed;
        TriggerLevelRow.Visibility = triggerRow ? Visibility.Visible : Visibility.Collapsed;
        LevelRowsHint.Text = _output == GameOutput.Physical
            ? "Kolun kendisinde rumble ve tetik gücünü oyun belirler; RW3 araya girmez. Seviye için sanal bir kol seç."
            : triggerRow ? "Tetik %100'ün üstünde zayıf tetik titreşimleri güçlenir; en güçlüsü aynı kalır." + (_padMode == WolverineControllerMode.Pc ? " Kol PC modunda: tetik motoru yok." : "")
            : "";
        MatrixPadNote.Text = _padMode switch
        {
            WolverineControllerMode.Xbox => "Kol Xbox modunda: tetik motorları ve avuçlar kullanılabilir.",
            WolverineControllerMode.Pc => "Kol PC modunda: avuçlar çalışır, tetik motorlarına ulaşılamaz (DualSense'te tetik efektleri gövdeye gider). Tetikler için kolu Xbox moduna al.",
            _ => ""
        };
    }

    /// <summary>The orange box: a game that still holds the real pad wins over the output's own caveat.</summary>
    private void ShowOutputWarning()
    {
        string? warning = _orch.PadHolderNote ?? OutputMatrix.Warning(_output, _padMode == WolverineControllerMode.Xbox);
        OutputWarning.Text = "⚠  " + warning;
        OutputWarningBox.Visibility = warning != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FeatureSub(OutputFeature f) => f switch
    {
        OutputFeature.PalmAudio => "Oyunun/bilgisayarın sesi avuçlarda (Sensa, melodi)",
        OutputFeature.PalmGame => "Avuçlarda; DualSense HD haptiği gönderen oyunlar",
        OutputFeature.GameRumble => "Oyunun normal titreşimi, gövde motorlarında",
        OutputFeature.GameTriggers => "Tetik içi motorlar (kol Xbox modundayken)",
        OutputFeature.SynthTriggers => "Oyun tetiğe komut gönderemiyorsa: rumble ve sesteki vuruşlardan (Xbox modu)",
        _ => ""
    };

    private System.Windows.Controls.Button MatrixCellFor(GameOutput o, OutputFeature f)
    {
        var support = OutputMatrix.Support(o, f);
        bool current = o == _output, on = current && _features.HasFlag(f);
        var cell = new System.Windows.Controls.Button { Style = (Style)FindResource("MatrixCell"), BorderBrush = CellLine };
        cell.Background = on ? CellOn : current ? CellCurrent : System.Windows.Media.Brushes.Transparent;
        string target = OutputMatrix.Label(OutputMatrix.Click(_output, _features, f, current ? null : o).Output);
        (cell.Content, cell.ToolTip, cell.IsEnabled) = (support, current) switch
        {
            (FeatureSupport.Yes, true) => (on ? "●" : "○", on ? "Açık · tıkla: kapat" : "Kapalı · tıkla: aç", true),
            (FeatureSupport.Yes, false) => ((object)"✓", $"{OutputMatrix.Label(o)} kolunda var · tıkla: {OutputMatrix.Label(o)} kola geç ve aç", true),
            (FeatureSupport.ByGame, true) => ("oyun", "Oyun bunu kola doğrudan gönderir; RW3 karışmaz.", false),
            (FeatureSupport.ByGame, false) => ("oyun", $"Kolun kendisinde oyun doğrudan gönderir · tıkla: {OutputMatrix.Label(o)}", true),
            (FeatureSupport.No, true) => ("—", $"{OutputMatrix.Label(o)} kolunda yok · tıkla: {target} kola geç ve aç", true),
            _ => ("—", $"{OutputMatrix.Label(o)} kolunda yok", false)
        };
        if (support != FeatureSupport.Yes || !current) cell.Foreground = on ? System.Windows.Media.Brushes.White : MutedBrush;
        if (on) cell.Foreground = System.Windows.Media.Brushes.White;
        if (support == FeatureSupport.ByGame) cell.FontSize = 11;
        if (on) cell.FontSize = 17;
        AutomationProperties.SetName(cell, $"{OutputMatrix.Label(f)} · {OutputMatrix.Label(o)}");
        cell.Click += (_, _) => ClickFeature(f, current ? null : o);
        return cell;
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        var mode = SelectedMode;
        if (_initialized && _run != RunState.Off) StopAll();
        _settings.Mode = mode;
        _settings.Route = HapticRouteCatalog.DefaultForMode(mode);
        _orch.ResetRetry();
        _orch.UserPickedNative = _initialized && mode == HapticMode.Native;
        if (_initialized)
        {
            try { _store.Save(_settings); } catch (Exception ex) { NoteError("Settings save", ex); }
            DiagnosticsService.Info("Selected mode: " + mode + " (auto-run).");
        }
        RefreshStatus();
        if (_initialized) _ = EnsureModeRunningAsync();
    }

    /// <summary>☰ combo on the pad: the next output in the selector's order.</summary>
    private void CycleMode()
    {
        var next = OutputMatrix.Outputs[(Array.IndexOf(OutputMatrix.Outputs, _output) + 1) % OutputMatrix.Outputs.Length];
        SetOutput(next, OutputMatrix.OnSelect(next, _features));
    }

    /// <summary>Starts the selected mode if it is not running (no-op for Normal or during tests).</summary>
    private Task EnsureModeRunningAsync() => _orch.EnsureRunningAsync();

    private async Task SetPalmsOrRestartAsync(bool on)
    {
        if (await _orch.SetVirtualPalmsAsync(on)) return;
        StopAll();
        _orch.ResetRetry();
        await EnsureModeRunningAsync();
    }

    private void StopAll()
    {
        _testCancel?.Cancel();
        _orch.StopOutputs();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        try
        {
            _tickCount++;
            _orch.Tick(_performance, _tickCount);   // CPU guard, liveness watchdog, auto-run
            if (_tickCount % 6 == 0) WatchForegroundGame();   // per-game pad profile, every 1.5 s
            // The mode can change by key combo at any time; recheck every 3 s while audio mode is shown.
            if (_tickCount % 12 == 0 && SelectedMode == HapticMode.Audio && !_padModeBusy) _ = RefreshPadOptionsAsync();
            if (_tickCount % 20 == 0) _ = RefreshBatteryAsync();   // every 5 s
            if (TabSettings.IsChecked == true && _bridge.IsVirtualDualSenseRunning) UpdateBridgeStatus();
            RefreshStatus();
        }
        catch (Exception ex) { NoteError("Status refresh", ex); }
    }

    private void RefreshStatus()
    {
        var mode = SelectedMode;
        var hapticSource = _settings.NativeHapticSource ?? NativeHapticSource.Game;
        UpdateBridgeCheck();
        // Detail settings under the matrix: DualSense's own rows, or the sound settings while the palms play sound.
        bool palmSound = _features.HasFlag(OutputFeature.PalmAudio);
        NativeSourceRows.Visibility = _output == GameOutput.DualSense ? Visibility.Visible : Visibility.Collapsed;
        AudioSourceRows.Visibility = _output != GameOutput.DualSense && palmSound ? Visibility.Visible : Visibility.Collapsed;
        NormalSourceRows.Visibility = _output == GameOutput.Physical && !palmSound ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in _outputMenus) item.Checked = item.Tag is GameOutput o && o == _output;
        ShowOutputWarning();
        if (_palmMenu != null) _palmMenu.Checked = palmSound;
        RouteNativeHint.Text = !_bridge.IsVirtualDualSenseRunning
            ? "Köprü, mod seçiliyken kendiliğinden başlar (ilk seferde bir kez yönetici izni). Oyunu köprü çalışırken aç."
            : _bridge.VirtualDualSenseMode == WolverineControllerMode.Xbox
                ? (_bridge.TriggerMotors ? "Xbox modu: tetik efektleri tetik motorlarında, rumble gövdede." : "Xbox modu, klasik: tetik efektleri gövdede (Ayarlar → tetik efektleri).")
                : "PC modu: tetik motorlarına ulaşılamaz; tetik efektleri gövdede" + (_settings.PalmTriggerFeel && hapticSource != NativeHapticSource.Audio ? " yerine avuçlarda." : ".");
        RouteVirtualButton.Content = _bridge.IsVirtualDualSenseRunning ? "Sanal köprüyü durdur" : "Sanal köprüyü başlat";
        RouteVirtualButton.IsEnabled = !_busy && !_starting;
        bool running = _run != RunState.Off;
        LevelPanel.Visibility = _run == RunState.Native && hapticSource == NativeHapticSource.Game
            ? Visibility.Visible : Visibility.Collapsed;
        string waitText = _busy ? "Test sürüyor; bitince otomatik devam eder."
            : _lastErrorNoted != null ? "Bekleniyor: " + _lastErrorNoted +
                (_nextAutoStartTick == long.MaxValue ? " Seçeneği kapatıp yeniden açarak dene." : " (birkaç saniyede bir yeniden denenir)")
            : "Başlatılıyor…";

        if (!running && !_busy && mode == HapticMode.Native && hapticSource == NativeHapticSource.Off &&
            !_settings.XboxNativeMix.RumbleEnabled && !_settings.XboxNativeMix.TriggersEnabled)
            waitText = "Hiçbir kaynak seçili değil: haptik kaynağı, tetik efektleri veya oyunun titreşiminden birini aç.";

        switch (mode)
        {
            case HapticMode.Normal:
                StatusTitle.Text = "Normal mod etkin";
                StatusDetail.Text = "Oyunun titreşimi doğrudan kola gider. Bu uygulamanın bir şey çalıştırmasına gerek yok.";
                ModeNote.Text = "Oyun hiç titreşim göndermiyorsa ya da avuçlarda his istiyorsan 'Sesten titreşim'i, oyun DualSense destekliyorsa 'DualSense oyunları'nı dene.";
                SetBadge(GoodBrush, "Normal");
                break;
            case HapticMode.Audio:
                var snap = _rumble.Snapshot();
                string route = _audioRoute switch
                {
                    WolverineMode.Pc => "PC modu → Sensa motorları (sol/sağ, v2)",
                    WolverineMode.Xbox => _combinedXbox != null ? $"Sanal Xbox · oyun geri bildirim raporu: {_combinedXbox.FeedbackReports}"
                        : _xboxAudio != null ? "Xbox modu → gövde motorları" : "Xbox modu → Sensa avuçlar (GIP, sol/sağ)",
                    _ => "Klasik Xbox titreşimi"
                };
                bool sound = _audioRoute switch
                {
                    WolverineMode.Pc => _bridge.AudioHasRecentSound,
                    WolverineMode.Xbox => _combinedXbox?.HasRecentSound ?? _xboxAudio?.HasRecentSound ?? _bridge.AudioHasRecentSound,
                    _ => _xboxAudio?.HasRecentSound ?? (snap.LastActiveSoundTick > 0 && Environment.TickCount64 - snap.LastActiveSoundTick < 3000)
                };
                string? device = _xboxAudio?.DeviceName ?? _bridge.AudioDeviceName;
                int delay = _xboxAudio?.EffectiveDelayMs ?? _bridge.AudioSyncDelayMs;
                StatusTitle.Text = running ? "Sesten titreşim çalışıyor" : "Sesten titreşim";
                StatusDetail.Text = running
                    ? route + " • " + (sound ? "ses algılanıyor" : "şu an ses yok veya çok sessiz") +
                      (device != null ? $" • dinlenen: {device}" : "") +
                      (delay > 0 ? $" • titreşim {delay} ms geciktirilir (Bluetooth; Ayarlar → Gelişmiş)" : "")
                    : waitText;
                ModeNote.Text = "İpucu: Synapse'te 'Audio to Haptics' açıksa kapat; yoksa iki sistem aynı anda titretir.";
                SetBadge(running ? GoodBrush : WarnBrush, running ? "Çalışıyor" : "Bekliyor");
                break;
            default:
                if (_bridge.IsVirtualDualSenseRunning && hapticSource == NativeHapticSource.Audio)
                {
                    var (_, _, triggers) = _bridge.VirtualDualSenseCounters;
                    bool capturing = _bridge.IsNativeAudioRunning;
                    StatusTitle.Text = capturing ? "DualSense oyunları · avuçlar sesten" : "Sanal DualSense hazır · ses yakalanamadı";
                    StatusDetail.Text = (capturing
                        ? (_bridge.NativeAudioHasRecentSound ? "Ses → avuçlar, " : "Ses bekleniyor (şu an sessiz), ")
                        : "Ses yakalama: " + (_bridge.NativeAudioFailure ?? "başlatılamadı") + ", ") +
                        (capturing && _bridge.NativeAudioDevice != null ? $"dinlenen: {_bridge.NativeAudioDevice}, " : "") +
                        $"tetik raporu {triggers}" +
                        (_bridge.VirtualDualSenseInputCheck.Length > 0 ? " • " + _bridge.VirtualDualSenseInputCheck : "");
                    SetBadge(capturing ? GoodBrush : WarnBrush, "Köprü açık");
                }
                else if (_bridge.IsVirtualDualSenseRunning && hapticSource == NativeHapticSource.Off)
                {
                    var (_, reports, triggers) = _bridge.VirtualDualSenseCounters;
                    StatusTitle.Text = "Sanal DualSense hazır";
                    StatusDetail.Text = $"Avuç haptiği kapalı · geri bildirim raporu {reports} · tetik raporu {triggers}";
                    SetBadge(GoodBrush, "Köprü açık");
                }
                else if (_bridge.IsVirtualDualSenseRunning)
                {
                    var (blocks, reports, triggers) = _bridge.VirtualDualSenseCounters;
                    bool xbox = _bridge.VirtualDualSenseMode == WolverineControllerMode.Xbox;
                    StatusTitle.Text = blocks > 0 ? "DualSense oyunları çalışıyor" : "Sanal DualSense hazır · oyun bekleniyor";
                    StatusDetail.Text = (xbox ? (XboxSensa.Enabled ? "Xbox modu: haptik → avuçlar, L2/R2 → tetik motorları" : "Xbox modu: haptik → gövde, L2/R2 → tetik motorları") : "PC modu: haptik → Sensa (avuç)") +
                        $" • haptik blok {blocks}, tetik raporu {triggers}" +
                        (_bridge.VirtualDualSenseInputCheck.Length > 0 ? " • " + _bridge.VirtualDualSenseInputCheck : "");
                    SetBadge(GoodBrush, "Köprü açık");
                }
                else if (running)
                {
                    bool signal = _bridge.HasRecentHapticSignal;
                    StatusTitle.Text = signal ? "Arka kanal PCM gözlendi" : "Native v2 açık · sinyal bekleniyor";
                    StatusDetail.Text = signal
                        ? NativeCaptureHealth.Describe(NativeCaptureState.RearChannelEnergyObserved) + " • v2 motor " +
                          _bridge.EngineTickHz.ToString("F0") + " kare/sn."
                        : "Kaynak: " + (_bridge.SourceName ?? "?") + ". DualSense haptiği destekleyen oyunu aç.";
                    LeftLevel.Value = Math.Clamp(_bridge.LeftRms * 4, 0, 1);
                    RightLevel.Value = Math.Clamp(_bridge.RightRms * 4, 0, 1);
                    SetBadge(WarnBrush, signal ? "Deneysel PCM" : "Hazır");
                }
                else
                {
                    StatusTitle.Text = "DualSense oyunları";
                    StatusDetail.Text = _nativeWaitNote != null && _lastErrorNoted == null && !_busy ? _nativeWaitNote : waitText;
                    SetBadge(WarnBrush, "Bekliyor");
                }
                ModeNote.Text = hapticSource switch
                {
                    NativeHapticSource.Game => "USB DualSense takılıysa onun haptik kanalı, değilse sanal DualSense köprüsü kullanılır.",
                    NativeHapticSource.Audio => "Synapse'te 'Audio to Haptics' açıksa kapat; yoksa iki sistem aynı anda titretir.",
                    _ => ""
                };
                break;
        }

        ResourceText.Text = "Uygulama CPU: %" + _performance.CpuPercent.ToString("F2") +
                            " · RAM: " + _performance.MemoryMb.ToString("F0") + " MB";
        DiagnosticsText.Text = _lastErrorNoted != null ? "Son sorun: " + _lastErrorNoted : "Son hata: yok";
    }

    private void SetBadge(Brush dot, string text)
    {
        RunBadgeDot.Fill = dot;
        RunBadgeText.Text = text;
    }

    // ───────────────────────── Test: Sensa sides ─────────────────────────

    private void SensaLeft_Click(object sender, RoutedEventArgs e) => _ = RunSensaTestAsync(HapticTestChannel.Left);
    private void SensaRight_Click(object sender, RoutedEventArgs e) => _ = RunSensaTestAsync(HapticTestChannel.Right);
    private void SensaBoth_Click(object sender, RoutedEventArgs e) => _ = RunSensaTestAsync(null);

    /// <summary>Like <see cref="BeginTest"/> but leaves the running mode alone (demo through the virtual bridge).</summary>
    private CancellationToken BeginTestKeepingOutputs()
    {
        _testCancel?.Cancel();
        _testCancel = new CancellationTokenSource();
        SetTestButtons(false);
        return _testCancel.Token;
    }

    private CancellationToken BeginTest()
    {
        if (_run != RunState.Off) StopAll();
        _testCancel?.Cancel();
        _testCancel = new CancellationTokenSource();
        SetTestButtons(false);
        return _testCancel.Token;
    }

    private void SetTestButtons(bool enabled)
    {
        SensaLeftBtn.IsEnabled = SensaRightBtn.IsEnabled = SensaBothBtn.IsEnabled = AudioPanBtn.IsEnabled =
            AudioPingPongBtn.IsEnabled = AudioDir8Btn.IsEnabled = AudioFrontBackBtn.IsEnabled = enabled;
        DemoPlayBtn.IsEnabled = DemoSceneCombo.IsEnabled = enabled;
        ChannelReplayBtn.IsEnabled = ChannelReferenceBtn.IsEnabled = ChannelEndpointBtn.IsEnabled = ChannelRefreshEndpointsBtn.IsEnabled = ChannelEndpointCombo.IsEnabled = enabled;
        ChannelSceneCombo.IsEnabled = ChannelMicCombo.IsEnabled = ChannelMicEnabled.IsEnabled = enabled;
        ChannelEndpointLevelEnabled.IsEnabled = enabled;
        SensaResetBtn.IsEnabled = enabled;
        XboxCombinedTestBtn.IsEnabled = enabled;
        XboxTriggerBackendBtn.IsEnabled = enabled;
        CalibBtn.IsEnabled = enabled;
    }

    private string? _channelReportPath;
    private void ChannelReplay_Click(object sender, RoutedEventArgs e) => _ = RunChannelLabAsync(false);
    private void ChannelReference_Click(object sender, RoutedEventArgs e) => _ = RunChannelLabAsync(true);
    private void ChannelEndpoint_Click(object sender, RoutedEventArgs e) => _ = RunChannelLabAsync(false, true);
    private async void ChannelRefreshEndpoints_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshChannelEndpointsAsync(); }
        catch (Exception ex) { ChannelStatus.Text = "Uç nokta listesi okunamadı: " + ex.Message; }
    }
    private async Task RefreshChannelEndpointsAsync()
    {
        var endpoints = await Task.Run(NativeDualSenseCapture.EnumeratePossibleSources);
        var compatible = new List<NativeDualSenseCapture.EndpointCandidate>();
        foreach (var endpoint in endpoints) if (endpoint.CanCapture) compatible.Add(endpoint);
        ChannelEndpointCombo.ItemsSource = compatible;
        ChannelEndpointCombo.SelectedIndex = compatible.Count == 1 ? 0 : -1;
    }
    private void ChannelStop_Click(object sender, RoutedEventArgs e)
    {
        _testCancel?.Cancel();
        _bridge.Stop();
    }
    private void ChannelReport_Click(object sender, RoutedEventArgs e)
    {
        if (_channelReportPath != null) OpenPath(_channelReportPath);
    }

    private async Task RunChannelLabAsync(bool reference, bool endpointRoute = false)
    {
        if (_busy || _starting || ChannelSceneCombo.SelectedItem is not ChannelLabScene scene) return;
        var chosenEndpoint = ChannelEndpointCombo.SelectedItem as NativeDualSenseCapture.EndpointCandidate;
        if (endpointRoute && chosenEndpoint == null)
        {
            ChannelStatus.Text = "4ch/48k uç noktasını yenile ve seç. Doğrudan PCM tekrarına geri dönülmedi.";
            return;
        }
        string? micId = null;
        if (!reference && ChannelMicEnabled.IsChecked == true)
        {
            if (ChannelMicCombo.SelectedItem is not LabMicrophone microphone)
            {
                ChannelStatus.Text = "Ölçüm için bir mikrofon seç; yoksa mikrofon ölçümünü kapat.";
                return;
            }
            micId = microphone.Id;
        }
        _busy = true;
        var token = BeginTest();
        _bridge.Stop(); // No other HAR owner may run during this independent lab operation.
        ChannelStatus.Text = "Hazırlanıyor • " + scene.Title;
        ChannelReportBtn.IsEnabled = false;
        _channelReportPath = null;
        try
        {
            if (endpointRoute)
            {
                var progress = new Progress<string>(message => ChannelStatus.Text = scene.Title + " • " + message);
                var result = await EndpointLabRunner.RunAsync(scene, chosenEndpoint!.Id, _settings.OutputLevelPercent,
                    _settings.NativeGainPercent, micId, token, progress, ChannelEndpointLevelEnabled.IsChecked == true);
                string folder = Path.Combine(Path.GetDirectoryName(DiagnosticsService.LogFile)!, "channel-lab");
                Directory.CreateDirectory(folder);
                _channelReportPath = Path.Combine(folder, "endpoint-" + Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(_channelReportPath, System.Text.Json.JsonSerializer.Serialize(result,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                ChannelReportBtn.IsEnabled = true;
                ChannelStatus.Text = "Gerçek WASAPI: " + result.LiveCapturedFrames + " çerçeve • L/R etkin blok " +
                    result.LiveLeftActiveBlocks + "/" + result.LiveRightActiveBlocks + " • örnekler birebir: " +
                    (result.SourceComparison.ExactActiveSamples ? "evet" : "hayır") + " • gözlenen kazanç " +
                    result.SourceComparison.ObservedGain.ToString("F3") + ". Sentetik kaynak; gerçek oyun/fiziksel HD doğrulanmadı.";
            }
            else if (reference)
            {
                var pcm = DualSenseChannelFixtures.Build(scene);
                string hash = DualSenseChannelFixtures.Sha256(pcm);
                var endpoint = await Task.Run(NativeBridgeService.FindDualSenseEndpoint) ??
                    throw new InvalidOperationException("DualSense 4ch/48k aygıtı yok; referans çalınmadı.");
                using var awakeStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var awake = Task.Run(() => DualSenseHidControl.KeepAwake(awakeStop.Token));
                try
                {
                    await Task.Delay(150, token);
                    await DualSensePatternPlayer.PlayPcm16Async(endpoint.Id, pcm, token);
                }
                finally { awakeStop.Cancel(); await awake; }
                ChannelStatus.Text = "DualSense Exclusive PCM gönderimi bitti. SHA256 " + hash[..16] +
                    "; fiziksel yanıt doğrulanmadı. Wolverine bu referans testinde çalıştırılmadı.";
            }
            else
            {
                var progress = new Progress<string>(message => ChannelStatus.Text = scene.Title + " • " + message);
                var result = await ChannelLabRunner.ReplayAsync(scene, _settings.OutputLevelPercent,
                    _settings.NativeGainPercent, micId, token, progress);
                _channelReportPath = ChannelLabRunner.SaveReport(result);
                ChannelReportBtn.IsEnabled = true;
                ChannelStatus.Text = "PCM değişmedi: " + (result.SourceSha256 == result.SourceAfterSha256 ? "evet" : "HAYIR") +
                    " • motor " + result.EngineHz.ToString("F0") + " Hz • " + result.SourceFrames + " kaynak çerçevesi" +
                    (result.Active == null ? " • mikrofon ölçülmedi." :
                        " • mikrofon RMS: " + result.Background!.BandRms.ToString("G3") + " → " +
                        result.Active.BandRms.ToString("G3") + " → " + result.Tail!.BandRms.ToString("G3")) +
                    " • USB kaynak / gerçek oyun / fiziksel HD doğrulanmadı.";
            }
        }
        catch (OperationCanceledException) { ChannelStatus.Text = "Durduruldu; çıkış kapatıldı. Tamamlanmış ölçüm raporu yok."; }
        catch (Exception ex) { NoteError("DualSense channel lab", ex); ChannelStatus.Text = "Test tamamlanmadı: " + ex.Message; }
        finally { _busy = false; SetTestButtons(true); }
    }

    // ───────────────────────── game signal simulator (virtual DualSense) ─────────────────────────

    private CancellationTokenSource? _gameSimCancel;

    private void GameSimCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (GameSimCombo.SelectedItem is GameSimScene s && GameSimStatus != null && _gameSimCancel == null)
            GameSimStatus.Text = s.Hint;
    }

    private void GameSimStop_Click(object sender, RoutedEventArgs e) => _gameSimCancel?.Cancel();

    private async void GameSim_Click(object sender, RoutedEventArgs e)
    {
        if (_gameSimCancel != null || GameSimCombo.SelectedItem is not GameSimScene scene) return;
        if (!_bridge.IsVirtualDualSenseRunning)
        {
            GameSimStatus.Text = "Önce Ayarlar → Sanal DualSense → köprüyü başlat. Simülasyon sanal DualSense'e, oyunun yolladığı gibi yollar.";
            return;
        }
        if ((scene.Id is "combined" or "all") &&
            (_bridge.VirtualDualSenseMode != WolverineControllerMode.Xbox || !_bridge.TriggerMotors))
        {
            GameSimStatus.Text = "Birleşik test için Wolverine Xbox modunda ve Ayarlar → DualSense tetik efektleri → Haptik + tetik motorları açık olmalı. Ayarlar otomatik değiştirilmedi.";
            return;
        }
        if (_bridge.VirtualDualSenseHidPath == null)
        {
            GameSimStatus.Text = "Sanal DualSense HID yolu henüz hazır değil; tetik raporlarını göndermek için köprünün hazır olmasını bekle.";
            return;
        }
        string? micId = ChannelMicEnabled.IsChecked == true && ChannelMicCombo.SelectedItem is LabMicrophone m ? m.Id : null;
        var run = new CancellationTokenSource();
        _gameSimCancel = run;
        GameSimBtn.IsEnabled = false;
        GameSimCombo.IsEnabled = false;
        var (h0, o0, t0) = _bridge.VirtualDualSenseCounters;
        long f0 = _bridge.DirectFramesSent;
        _bridge.MarkVirtualHapticPeaks();
        GameSimStatus.Text = "Çalıyor: " + scene.Title + " — " + scene.Hint;
        try
        {
            bool expectsPcm = GameSignalSimulator.UsesPcm(scene.Id);
            string? endpoint = expectsPcm ? await Task.Run(GameSignalSimulator.FindEndpoint) : null;
            run.Token.ThrowIfCancellationRequested();
            if (expectsPcm && endpoint == null) { GameSimStatus.Text = "Tek bir DualSense ses uç noktası bulunamadı. Sanal köprü açık olmalı; fiziksel DualSense bağlıysa test sırasında ayır."; return; }
            long x0 = _bridge.VirtualXboxMotorWrites;
            var progress = new Progress<string>(hint =>
            {
                if (ReferenceEquals(_gameSimCancel, run) && !run.IsCancellationRequested)
                    GameSimStatus.Text = "Çalıyor: " + scene.Title + "\n" + hint;
            });
            var res = await GameSignalSimulator.PlayAsync(scene.Id, endpoint, _bridge.VirtualDualSenseHidPath, micId, run.Token, progress);
            await Task.Delay(300);
            var (h1, o1, t1) = _bridge.VirtualDualSenseCounters;
            long frames = _bridge.DirectFramesSent - f0;
            var (pl, pr) = _bridge.VirtualHapticPeaks;
            bool xbox = _bridge.VirtualDualSenseMode == WolverineControllerMode.Xbox;
            GameSimStatus.Text = GameSimVerdict.Describe(h1 - h0, pl, pr, frames, res.ReportsWritten, t1 - t0, res.HidError, res.MicDb,
                xbox ? _bridge.VirtualXboxMotorWrites - x0 : null, xbox ? _bridge.VirtualXboxStatus : null, expectsPcm);
            DiagnosticsService.Info("Game simulator " + scene.Id + ": " + GameSimStatus.Text.Replace(Environment.NewLine, " | ") + " | " + _bridge.SensaEngineSummary);
        }
        catch (OperationCanceledException) { GameSimStatus.Text = "Durduruldu."; }
        catch (Exception ex) { NoteError("Game simulator", ex); GameSimStatus.Text = "Hata: " + ex.Message; }
        finally { run.Dispose(); _gameSimCancel = null; GameSimBtn.IsEnabled = true; GameSimCombo.IsEnabled = true; }
    }

    private async void DemoSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _starting || DemoSceneCombo.SelectedItem is not ChannelLabScene { Demo: { } demo }) return;
        _busy = true;
        // A running virtual bridge stays up: the demo is played into it like a game.
        bool throughBridge = DemoDevDualSense.IsChecked != true && _bridge.IsVirtualDualSenseRunning;
        var token = throughBridge ? BeginTestKeepingOutputs() : BeginTest();
        DemoStatus.Text = NativeDemoSignals.Caption(demo, 0);
        try
        {
            var progress = new Progress<int>(ms => DemoStatus.Text = NativeDemoSignals.Caption(demo, ms));
            if (DemoDevDualSense.IsChecked == true)
            {
                await PlayDemoOnDualSenseAsync(demo, progress, token);
                DemoStatus.Text = NativeDemoSignals.Title(demo) + " bitti • DualSense (Exclusive; fiziksel yanıt teyit edilmedi)";
            }
            else
            {
                var route = DemoRoutePolicy.Choose(throughBridge, throughBridge ? WolverineControllerMode.NotFound : await Task.Run(WolverineModeControl.Detect), XboxSensa.Enabled);
                var pcm = DualSenseChannelFixtures.Build(new ChannelLabScene("demo:" + demo, NativeDemoSignals.Title(demo), demo));
                var (l, r) = DemoRoutePolicy.HapticChannels(pcm);
                switch (route)
                {
                    case DemoRoute.VirtualBridge:
                        string endpoint = await Task.Run(GameSignalSimulator.FindEndpoint)
                            ?? throw new InvalidOperationException("Sanal DualSense ses uç noktası bulunamadı.");
                        await DemoRouting.PlayToEndpointAsync(endpoint, l, r, progress, token);
                        break;
                    case DemoRoute.XboxBody:
                        await DemoRouting.PlayToXboxBodyAsync(l, r, _settings.PreferredXInputSlot, _settings.OutputLevelPercent, progress, token);
                        break;
                    case DemoRoute.Sensa:
                        if (!await _bridge.PlayDemoAsync(demo, token, progress)) throw new InvalidOperationException(_bridge.SensaStatus);
                        break;
                    default:
                        throw new InvalidOperationException("Wolverine bulunamadı (kablo ya da alıcıyla bağlı ve açık olmalı).");
                }
                DemoStatus.Text = NativeDemoSignals.Title(demo) + " bitti • " + DemoRoutePolicy.Describe(route);
                bool xboxBody = route == DemoRoute.XboxBody ||
                    route == DemoRoute.VirtualBridge && _bridge.VirtualDualSenseMode == WolverineControllerMode.Xbox;
                if (xboxBody)   // the demos' frequencies and left/right need Sensa (PC mode); say so instead of seeming broken
                    DemoStatus.Text += Environment.NewLine + "Xbox modunda gövde motorları yalnız şiddet verir: frekans (30–400 Hz) ve net sol/sağ yoktur. " +
                                       "Sensa'nın frekanslı, ayrık hissi için PC moduna geç: ○ + Menü + A (2 sn).";
                DiagnosticsService.Info("Demo " + demo + " played via " + route + ".");
            }
            if (DemoDevDualSense.IsChecked == true) DiagnosticsService.Info("Demo " + demo + " played on DualSense.");
        }
        catch (OperationCanceledException) { DemoStatus.Text = "Durduruldu."; }
        catch (Exception ex)
        {
            NoteError("Native demo", ex);
            DemoStatus.Text = "Çalınamadı: " + ex.Message;
        }
        finally
        {
            _busy = false;
            SetTestButtons(true);
        }
    }

    /// <summary>Plays a demo's PCM directly on the USB DualSense (reference), keeping its haptic path awake.</summary>
    private static async Task PlayDemoOnDualSenseAsync(NativeDemo demo, IProgress<int> progress, CancellationToken token)
    {
        var endpoint = await Task.Run(NativeBridgeService.FindDualSenseEndpoint) ??
            throw new InvalidOperationException("4 kanallı DualSense ses aygıtı bulunamadı; DualSense'i USB ile tak.");
        var pcm = DualSenseChannelFixtures.Build(new ChannelLabScene("demo:" + demo, NativeDemoSignals.Title(demo), demo));
        using var keepAliveStop = new CancellationTokenSource();
        var keepAlive = Task.Run(() => { try { DualSenseHidControl.KeepAwake(keepAliveStop.Token); } catch { } });
        var sw = Stopwatch.StartNew();
        using var progressStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ticker = Task.Run(async () =>
        {
            while (!progressStop.IsCancellationRequested)
            {
                progress.Report((int)sw.ElapsedMilliseconds);
                try { await Task.Delay(50, progressStop.Token); } catch (OperationCanceledException) { }
            }
        });
        try
        {
            await Task.Delay(150, token);
            sw.Restart();
            await DualSensePatternPlayer.PlayPcm16Async(endpoint.Id, pcm, token);
        }
        finally
        {
            progressStop.Cancel();
            keepAliveStop.Cancel();
            await keepAlive;
            await ticker;
        }
    }

    private async Task RunSensaTestAsync(HapticTestChannel? side)
    {
        if (DevXbox.IsChecked == true) { await RunXInputTestAsync(side); return; }
        // Xbox mode without the XboxSensa setting has no Sensa route: test the body motors instead of failing.
        if (DevWolverine.IsChecked == true && !_busy && !_starting && !XboxSensa.Enabled &&
            await Task.Run(WolverineModeControl.Detect) == WolverineControllerMode.Xbox)
        {
            await RunXInputTestAsync(side);
            SensaTestStatus.Text = "Kol Xbox modunda ve 'Xbox modunda Sensa' ayarı kapalı: gövde motorları test edildi.";
            return;
        }
        if (_busy || _starting) return;
        _busy = true;
        var token = BeginTest();
        SensaAskPanel.Visibility = Visibility.Collapsed;
        string label = side == HapticTestChannel.Left ? "Sol" : side == HapticTestChannel.Right ? "Sağ" : "İki taraf";
        bool dualSense = DevDualSense.IsChecked == true;
        string device = dualSense ? "DualSense" : "Wolverine";
        SensaTestStatus.Text = device + " · " + label + " deseni çalıyor…";
        try
        {
            if (dualSense)
            {
                var endpoint = await Task.Run(NativeBridgeService.FindDualSenseEndpoint) ??
                    throw new InvalidOperationException("4 kanallı DualSense ses aygıtı bulunamadı; DualSense'i USB ile tak.");
                // Wake the haptic path (power-save / haptic mute off). Live controller state only.
                try
                {
                    string hidPath = await Task.Run(DualSenseHidControl.WakeHaptics);
                    DiagnosticsService.Info("DualSense haptic wake report (AllowAudioMute, MuteControl=0) sent to " + hidPath);
                }
                catch (Exception wakeError)
                {
                    DiagnosticsService.Error("DualSense haptic wake", wakeError);
                    SensaTestStatus.Text = "Uyarı: DualSense uyandırma raporu gönderilemedi (" + wakeError.Message + "). Yine de çalınıyor…";
                }
                // Keep the haptic path alive with output reports every 20 ms while the pattern plays.
                using var keepAliveStop = new CancellationTokenSource();
                var keepAlive = Task.Run(() => DualSenseHidControl.KeepAwake(keepAliveStop.Token));
                try
                {
                    await Task.Delay(150, token); // let the controller power the path before audio
                    await DualSensePatternPlayer.PlayAsync(endpoint.Id,
                        side != HapticTestChannel.Right, side != HapticTestChannel.Left, token);
                }
                finally
                {
                    keepAliveStop.Cancel();
                    try { DiagnosticsService.Info("DualSense keep-alive reports sent: " + await keepAlive); }
                    catch (Exception keepError) { DiagnosticsService.Error("DualSense keep-alive", keepError); }
                }
                DiagnosticsService.Info("DualSense reference pattern " + label + " played on rear channel(s) of " +
                    endpoint.Name + " (Exclusive PCM16 quad; physical response not verified)");
            }
            else
            {
                bool ok = side is { } s ? await _bridge.TestSideAsync(s, token) : await _bridge.TestBothAsync(token);
                if (!ok) throw new InvalidOperationException(_bridge.SensaStatus);
                DiagnosticsService.Info("Sensa test pattern " + label + " sent (target " +
                    (side == HapticTestChannel.Right ? SensaStereoPrototype.RightTarget.Label : SensaStereoPrototype.LeftTarget.Label) + ").");
            }
            SensaTestStatus.Text = device + " · " + label + " deseni çalındı" +
                (dualSense ? " (Exclusive PCM16; fiziksel yanıt teyidi bekleniyor)." : ".");
            if (side is { } asked)
            {
                _askingSide = asked;
                _askingDualSense = dualSense;
                SensaAskText.Text = device + " · " + label + " — nerede hissettin?";
                SensaAskPanel.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { SensaTestStatus.Text = "Test durduruldu."; }
        catch (Exception ex)
        {
            NoteError("Sensa test", ex);
            SensaTestStatus.Text = "Gönderilemedi: " + ex.Message;
        }
        finally
        {
            _busy = false;
            SetTestButtons(true);
        }
    }

    /// <summary>
    /// Audio-haptics check: runs the "Sesten titreşim" route for the controller's current mode
    /// and plays a bass tone gliding left → right → left on the default playback device.
    /// </summary>
    private async void XboxCombinedTest_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _starting || _gameSimCancel != null) return;
        _busy = true;
        var token = BeginTest();
        SensaAskPanel.Visibility = Visibility.Collapsed;
        try
        {
            var status = new Progress<string>(phase => SensaTestStatus.Text = "Xbox test · " + phase);
            if (ReferenceEquals(sender, XboxTriggerBackendBtn))
            {
                SensaTestStatus.Text = "Tetik çıkış testi hazırlanıyor…";
                await Task.Run(() => XboxAudioGameBridge.TestTriggerBackendsAsync(_settings.OutputLevelPercent, status, token), token);
                SensaTestStatus.Text = "LT/RT çıkış testi bitti. Hangi çıkışta ve hangi tarafta titreşim hissettiğini kaydet.";
            }
            else
            {
                var result = await Task.Run(() => XboxAudioGameBridge.RunSyntheticTestAsync(
                    _settings.AudioProfile, _settings.OutputLevelPercent, status, token), token);
                SensaTestStatus.Text = $"Sentetik test bitti · {result.Reports} rapor · {result.Writes} GameInput yazımı. Motor hissini aşamalara göre değerlendir.";
            }
            DiagnosticsService.Info(SensaTestStatus.Text);
        }
        catch (OperationCanceledException) { SensaTestStatus.Text = "Xbox testi durduruldu."; }
        catch (Exception ex) { NoteError("Xbox birleşik test", ex); SensaTestStatus.Text = "Xbox testi çalışmadı: " + ex.Message; }
        finally { _busy = false; SetTestButtons(true); }
    }

    private async void AudioPan_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var kind = sender is FrameworkElement { Tag: string tag } && Enum.TryParse<AudioTestKind>(tag, out var k) ? k : AudioTestKind.Glide;
        _busy = true;
        var token = BeginTest();
        SensaAskPanel.Visibility = Visibility.Collapsed;
        AudioHapticsBridge? xbox = null;
        try
        {
            var mode = await Task.Run(WolverineModeDetector.Detect);
            string route;
            if (mode == WolverineMode.Pc)
            {
                // The test follows the on-screen caption, not a speaker: no Bluetooth sync delay.
                await _bridge.StartAudioToSensaAsync(token, null, 0, applySensitivity: false, profile: _settings.AudioProfile);
                route = "PC modu → Sensa motorları";
            }
            else if (mode == WolverineMode.Xbox)
            {
                xbox = new AudioHapticsBridge(new XboxAudioSink { OutputLevelPercent = _settings.OutputLevelPercent, PreferredIndex = _settings.PreferredXInputSlot }) { DelayOverrideMs = 0, Profile = _settings.AudioProfile, ApplyLevelShaping = false };
                xbox.Start();
                route = "Xbox modu → yalnız gövde motorları";
            }
            else throw new InvalidOperationException("Wolverine bulunamadı (PC veya Xbox modunda bağlı olmalı).");
            await Task.Delay(300, token);
            var progress = new Progress<int>(ms => SensaTestStatus.Text = AudioPanTest.Caption(kind, ms) + "  (" + route + ")");
            await AudioPanTest.PlayAsync(kind, progress, token);
            await Task.Delay(400, token);   // let the last frames finish before the engine stops
            string expect = kind switch
            {
                AudioTestKind.PingPong => "Titreşim sırayla tamamen sol, tamamen sağ elde hissedilmeli.",
                AudioTestKind.Directions8 => "Sağ/sol konumla, ön keskin tıkırtıyla, arka derin uğultuyla hissedilmeli.",
                AudioTestKind.FrontBack => "Ön: keskin hızlı tıkırtı, arka: derin yumuşak uğultu; ikisi de iki elde.",
                _ => "Bas önce sol elde, sonra sağda, sonra yine solda hissedilmeli."
            };
            SensaTestStatus.Text = AudioPanTest.Title(kind) + " bitti (" + route + "). " + expect + " " + SynapseA2HWarning;
            DiagnosticsService.Info("Audio test " + kind + " played via " + route + ".");
        }
        catch (OperationCanceledException) { SensaTestStatus.Text = "Ses testi durduruldu."; }
        catch (Exception ex)
        {
            NoteError("Audio pan test", ex);
            SensaTestStatus.Text = "Ses testi çalışmadı: " + ex.Message;
        }
        finally
        {
            xbox?.Dispose();
            _bridge.Stop();
            _busy = false;
            SetTestButtons(true);
        }
    }

    /// <summary>
    /// Synapse's own "Audio to Haptics" also turns all PC audio into Sensa vibration (with its own
    /// delay and long tail). Measured 2026-11-07: with RW3's engine OFF, the test tone still made the
    /// controller vibrate for 6+ s after the audio ended. It must be off for RW3 audio modes.
    /// </summary>
    private const string SynapseA2HWarning =
        "Titreşim gecikiyor ya da test bitince sürüyorsa başka bir ses→titreşim aracı çalışıyor: " +
        "Synapse 'Audio to Haptics' veya DSX 'Audio to Haptics' (yakındaki DualSense'i titretir). İkisini de kapat.";

    private async void SensaReset_Click(object sender, RoutedEventArgs e)
    {
        // Works even mid-test: cancel, fully quit HAR + Razer provider, then start clean.
        _testCancel?.Cancel();
        SensaAskPanel.Visibility = Visibility.Collapsed;
        _askingSide = null;
        SensaResetBtn.IsEnabled = false;
        SensaTestStatus.Text = "Sıfırlanıyor…";
        try
        {
            StopAll();
            await Task.Run(_bridge.Stop);
            await _bridge.EnsureSensaAsync();
            SensaTestStatus.Text = "Motor sıfırlandı ve temiz başlatıldı. Tekrar dene.";
            DiagnosticsService.Info("User reset Sensa engine from Test tab.");
        }
        catch (Exception ex)
        {
            NoteError("Sensa reset", ex);
            SensaTestStatus.Text = "Sıfırlanamadı: " + ex.Message;
        }
        finally
        {
            _busy = false;
            SensaResetBtn.IsEnabled = true;
            SetTestButtons(true);
        }
    }

    private enum SideFeel { Untested, Clean, Leak, NotFelt }
    private readonly Dictionary<(bool DualSense, HapticTestChannel Side), SideFeel> _feel = new();
    private bool _askingDualSense;

    private void SensaFeltClean_Click(object sender, RoutedEventArgs e) => RecordFelt(SideFeel.Clean);
    private void SensaFeltLeak_Click(object sender, RoutedEventArgs e) => RecordFelt(SideFeel.Leak);
    private void SensaFeltNo_Click(object sender, RoutedEventArgs e) => RecordFelt(SideFeel.NotFelt);

    private void TestDevice_Checked(object sender, RoutedEventArgs e)
    {
        if (SensaAskPanel == null) return;
        SensaAskPanel.Visibility = Visibility.Collapsed;
        _askingSide = null;
        SensaResetBtn.Visibility = DevWolverine.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RecordFelt(SideFeel feel)
    {
        if (_askingSide is not { } side) return;
        _feel[(_askingDualSense, side)] = feel;
        DiagnosticsService.Info("User physical rating: " + (_askingDualSense ? "DualSense" : "Wolverine") +
            " " + side + " = " + feel + (_askingDualSense ? "" :
            " (targets " + SensaStereoPrototype.LeftTarget.Label + " / " + SensaStereoPrototype.RightTarget.Label + ")"));
        _askingSide = null;
        SensaAskPanel.Visibility = Visibility.Collapsed;
        ShowFeelResults();
    }

    private void ShowFeelResults()
    {
        SensaWolverineResult.Text = "Wolverine   " + FeelText(false);
        SensaDualSenseResult.Text = "DualSense   " + FeelText(true);
    }

    private string FeelText(bool dualSense) =>
        "Sol: " + Describe(_feel.GetValueOrDefault((dualSense, HapticTestChannel.Left))) +
        "    Sağ: " + Describe(_feel.GetValueOrDefault((dualSense, HapticTestChannel.Right)));

    private static string Describe(SideFeel feel) => feel switch
    {
        SideFeel.Clean => "✓ sadece bu tarafta",
        SideFeel.Leak => "⚠ iki tarafa sızıyor",
        SideFeel.NotFelt => "✕ hissedilmedi",
        _ => "–"
    };

    // ───────────────────────── controller control ─────────────────────────
    // The whole app can be driven from the controller:
    //   LB/RB = tabs · D-pad/left stick = move focus · A = select · B = back/cancel
    //   Menu (☰) = next mode. Test prompts take priority over navigation.
    // Input is only acted on while one of THIS app's windows is in the foreground,
    // so presses made while playing a game never trigger anything here.

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private void PadTimer_Tick(object? sender, EventArgs e)
    {
        ushort buttons = XInputHaptics.ReadButtonsAnyPad(includeStickAsDpad: !_capturingPadShortcut);
        buttons |= WinUsbGipTransport.Shared.ButtonsForUi();   // direct mode: the pad is not on XInput
        ushort pressed = (ushort)(buttons & ~_prevPadButtons);
        _prevPadButtons = buttons;
        if (pressed != 0) RgbDemoPadPressed();   // RGB page: the Reactive demo lights up

        if (_capturingPadShortcut)
        {
            HandleShortcutPadCaptureTick(buttons);
            return;
        }

        // Evaluate background/custom controller combo shortcuts (require 2+ buttons or hold duration).
        bool customFired = EvaluateCustomControllerShortcuts(buttons);
        if (customFired || pressed == 0 || !IsVisible) return;

        try { HandlePadPress(pressed, buttons); }
        catch (Exception ex) { NoteError("Controller input", ex); }
    }

    private static bool Has(ushort pressed, ushort mask) => (pressed & mask) != 0;

    private void HandlePadPress(ushort p, ushort heldButtons)
    {
        IntPtr fg = GetForegroundWindow();
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid != (uint)Environment.ProcessId) return;      // a game or other app has focus
        IntPtr main = new WindowInteropHelper(this).Handle;
        if (fg != main)
        {
            ForwardPadToForeignWindow(p);                    // MessageBox or a secondary window
            return;
        }

        // If the user is holding a multi-button combo (e.g. View + D-Pad Up), do not also trigger single-button UI navigation.
        if (ShortcutManager.CountBits(heldButtons) >= 2) return;

        // 0) General calibration owns the controller while its panel is up.
        if (CalibPanel.Visibility == Visibility.Visible)
        {
            int answer = Has(p, XInputHaptics.ButtonX) ? 0 : Has(p, XInputHaptics.ButtonA) ? 1 : Has(p, XInputHaptics.ButtonB) ? 2
                : Has(p, XInputHaptics.ButtonY) ? 3 : Has(p, XInputHaptics.ButtonView) ? CalibReplay
                : Has(p, XInputHaptics.ButtonMenu) ? CalibQuit : int.MinValue;
            if (answer != int.MinValue) _calibAnswer?.TrySetResult(answer);
            return;
        }

        // 0b) First-start guide: D-pad up/down between its four controls, A presses / toggles. Nothing behind it.
        if (GuidePanel.Visibility == Visibility.Visible && GeneralPage.Visibility == Visibility.Visible)
        {
            System.Windows.Controls.Control[] items = { GuideAudioBtn, GuideNativeBtn, GuideNormalBtn, GuideAutostart };
            int at = Math.Max(0, Array.FindIndex(items, c => c.IsKeyboardFocused));
            if (Has(p, XInputHaptics.ButtonDpadDown)) items[(at + 1) % items.Length].Focus();
            else if (Has(p, XInputHaptics.ButtonDpadUp)) items[(at + items.Length - 1) % items.Length].Focus();
            else if (Has(p, XInputHaptics.ButtonA))
            {
                if (items[at] is System.Windows.Controls.Button b) GuideChoice_Click(b, new RoutedEventArgs());
                else GuideAutostart.IsChecked = GuideAutostart.IsChecked != true;
            }
            return;
        }

        // 1) Test prompts waiting for an answer.
        if (TestPage.Visibility == Visibility.Visible)
        {
            if (SensaAskPanel.Visibility == Visibility.Visible && !_busy)
            {
                if (Has(p, XInputHaptics.ButtonA)) { RecordFelt(SideFeel.Clean); return; }
                if (Has(p, XInputHaptics.ButtonX)) { RecordFelt(SideFeel.Leak); return; }
                if (Has(p, XInputHaptics.ButtonB)) { RecordFelt(SideFeel.NotFelt); return; }
            }
        }

        // 2) Global navigation.
        if (Has(p, XInputHaptics.ButtonLeftShoulder)) { SwitchTab(-1); return; }
        if (Has(p, XInputHaptics.ButtonRightShoulder)) { SwitchTab(+1); return; }
        if (Has(p, XInputHaptics.ButtonMenu)) { CycleMode(); return; }
        if (Has(p, XInputHaptics.ButtonB))
        {
            if (_busy) _testCancel?.Cancel();                // stop a running test/demo
            else if (TabGeneral.IsChecked != true) TabGeneral.IsChecked = true;
            return;
        }
        if (Has(p, XInputHaptics.ButtonDpadUp)) { MoveFocusPad(FocusNavigationDirection.Up); return; }
        if (Has(p, XInputHaptics.ButtonDpadDown)) { MoveFocusPad(FocusNavigationDirection.Down); return; }
        if (Has(p, XInputHaptics.ButtonDpadLeft)) { MoveFocusPad(FocusNavigationDirection.Left); return; }
        if (Has(p, XInputHaptics.ButtonDpadRight)) { MoveFocusPad(FocusNavigationDirection.Right); return; }
        if (Has(p, XInputHaptics.ButtonA)) ActivateFocused();
    }

    private FrameworkElement CurrentPage =>
        TabRgb.IsChecked == true ? RgbPage : TabShortcuts.IsChecked == true ? ShortcutsPage : TabTest.IsChecked == true ? TestPage : TabSettings.IsChecked == true ? SettingsPage : GeneralPage;

    private void SwitchTab(int delta)
    {
        var tabs = new[] { TabGeneral, TabRgb, TabShortcuts, TabTest, TabSettings };
        int current = Array.FindIndex(tabs, t => t.IsChecked == true);
        int next = (current + delta + tabs.Length) % tabs.Length;
        tabs[next].IsChecked = true;
        FocusFirstIn(CurrentPage);
    }

    private void FocusFirstIn(FrameworkElement page) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            // On Genel the natural starting point is the selected mode card.
            if (ReferenceEquals(page, GeneralPage))
            {
                if (OutputTile(_output).Focus()) return;
            }
            Keyboard.Focus(page);
            page.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }));

    private void MoveFocusPad(FocusNavigationDirection direction)
    {
        // Nothing focused yet (or focus is outside the visible page): start at its first item.
        if (Keyboard.FocusedElement is not UIElement focused || !focused.IsVisible ||
            (!CurrentPage.IsAncestorOf((DependencyObject)focused) && !IsTabButton(focused)))
        {
            FocusFirstIn(CurrentPage);
            return;
        }
        focused.MoveFocus(new TraversalRequest(direction));
    }

    private bool IsTabButton(object element) =>
        ReferenceEquals(element, TabGeneral) || ReferenceEquals(element, TabRgb) || ReferenceEquals(element, TabShortcuts) || ReferenceEquals(element, TabTest) || ReferenceEquals(element, TabSettings);

    private static void ActivateFocused()
    {
        switch (Keyboard.FocusedElement)
        {
            case RadioButton { IsEnabled: true } rb:
                rb.IsChecked = true;
                break;
            case System.Windows.Controls.CheckBox { IsEnabled: true } cb:
                cb.IsChecked = cb.IsChecked != true;
                break;
            case System.Windows.Controls.Button { IsEnabled: true } b:
                b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, b));
                break;
            case System.Windows.Controls.ComboBox { IsEnabled: true, Items.Count: > 0 } combo:
                combo.SelectedIndex = (combo.SelectedIndex + 1) % combo.Items.Count;
                break;
        }
    }

    /// <summary>
    /// Message boxes and the advanced windows are driven with synthetic keys:
    /// A = Space (press focused button), B = Esc, D-pad = arrow keys / Tab.
    /// </summary>
    private static void ForwardPadToForeignWindow(ushort p)
    {
        string? keys =
            Has(p, XInputHaptics.ButtonA) ? " " :
            Has(p, XInputHaptics.ButtonB) ? "{ESC}" :
            Has(p, XInputHaptics.ButtonDpadLeft) ? "+{TAB}" :
            Has(p, XInputHaptics.ButtonDpadRight) ? "{TAB}" :
            Has(p, XInputHaptics.ButtonDpadUp) ? "+{TAB}" :
            Has(p, XInputHaptics.ButtonDpadDown) ? "{TAB}" : null;
        if (keys != null) Forms.SendKeys.SendWait(keys);
    }

    // ───────────────────────── Test: general calibration (blind, controller-driven) ─────────────────────────

    private const int CalibReplay = -1, CalibQuit = -2;
    private TaskCompletionSource<int>? _calibAnswer;
    private static string CalibrationFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RW3ProNativeDSHaptics", "calibration");

    private void Calibration_Click(object sender, RoutedEventArgs e) => _ = RunCalibrationAsync();

    private void CalibrationFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(CalibrationFolder); Process.Start(new ProcessStartInfo("explorer.exe", CalibrationFolder) { UseShellExecute = true }); }
        catch (Exception ex) { NoteError("Kalibrasyon klasörü", ex); }
    }

    private void CalibOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out int i)) _calibAnswer?.TrySetResult(i);
    }

    private void CalibKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (CalibPanel.Visibility != Visibility.Visible) return;
        int answer = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1, Key.D3 or Key.NumPad3 => 2, Key.D4 or Key.NumPad4 => 3,
            Key.R => CalibReplay, Key.Escape => CalibQuit, Key.Enter or Key.Space => 1, _ => int.MinValue
        };
        if (answer == int.MinValue) return;
        _calibAnswer?.TrySetResult(answer);
        e.Handled = true;
    }

    private async Task<int> AwaitCalibAnswerAsync(CancellationToken token)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calibAnswer = tcs;
        using (token.Register(() => tcs.TrySetCanceled()))
        {
            try { return await tcs.Task; }
            finally { _calibAnswer = null; }
        }
    }

    private void ShowCalibOptions(IReadOnlyList<string>? options)
    {
        CalibOptions.Visibility = options == null ? Visibility.Hidden : Visibility.Visible;
        if (options == null) return;
        CalibOptText0.Text = options[0]; CalibOptText1.Text = options[1]; CalibOptText2.Text = options[2];
        bool four = options.Count > 3;                   // locate trials add "Orta" (Y); 1-or-2 trials keep 3
        CalibOpt3.Visibility = four ? Visibility.Visible : Visibility.Collapsed;
        CalibOptions.Columns = four ? 4 : 3;
        CalibOptText3.Text = four ? options[3] : "";
    }

    private async Task PlayCalibTrialAsync(CalibrationRig rig, CalTrial t, string progress, CancellationToken token)
    {
        ShowCalibOptions(null);
        CalibProgress.Text = progress;
        if (t.Second == null)
        {
            CalibQuestion.Text = "Dikkat…"; await Task.Delay(700, token);
            CalibQuestion.Text = "● ÇALIYOR"; await rig.PlayAsync(t.First, token);
        }
        else
        {
            CalibQuestion.Text = "Dikkat…  (iki titreşim gelecek)"; await Task.Delay(700, token);
            CalibQuestion.Text = "1"; await rig.PlayAsync(t.First, token);
            CalibQuestion.Text = "…"; await Task.Delay(800, token);
            CalibQuestion.Text = "2"; await rig.PlayAsync(t.Second, token);
        }
    }

    /// <summary>Blind general calibration: shuffled locate and 1-or-2 trials, answered with X/A/B on the controller.
    /// Raw data (JSON lines) and a summary are saved under %LOCALAPPDATA%\RW3ProNativeDSHaptics\calibration.</summary>
    private async Task RunCalibrationAsync()
    {
        if (_busy || _starting) return;
        _busy = true;
        var token = BeginTest();
        CalibPanel.Visibility = Visibility.Visible;
        CalibSummary.Text = ""; ShowCalibOptions(null);
        CalibrationRig? rig = null;
        var results = new List<CalResult>();
        CalCapabilities? caps = null;
        bool saved = false;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        void Save()
        {
            if (saved || results.Count == 0 || caps == null) return;
            saved = true;
            Directory.CreateDirectory(CalibrationFolder);
            string raw = Path.Combine(CalibrationFolder, $"calibration-{stamp}.jsonl"), sum = Path.Combine(CalibrationFolder, $"calibration-{stamp}-ozet.txt");
            File.WriteAllLines(raw, results.Select((r, i) => CalibrationScoring.ToJsonLine(i + 1, r)));
            string text = CalibrationScoring.Summarize(results, caps);
            File.WriteAllText(sum, text);
            CalibSummary.Text = text;
            CalibStatus.Text = $"Son kalibrasyon: {results.Count} deneme, {caps.Mode} modu → {sum}";
            DiagnosticsService.Info("General calibration saved: " + raw + Environment.NewLine + text);
        }
        try
        {
            CalibProgress.Text = "Genel kalibrasyon testi";
            CalibQuestion.Text = "Kol hazırlanıyor…";
            await Task.Delay(500, token);                 // let the stopped modes release the devices
            rig = await CalibrationRig.OpenAsync(token);
            caps = rig.Caps;
            if (!caps.Any)
            {
                CalibQuestion.Text = "Wolverine bulunamadı (PC ya da Xbox modunda bağlı olmalı). Çıkmak için Ⓐ.";
                await AwaitCalibAnswerAsync(token);
                return;
            }
            var plan = CalibrationPlan.Build(caps, Environment.TickCount);
            string parts = string.Join(", ", new[] { caps.SensaPalms ? "avuçlar" : null, caps.SensaTriggers || caps.RumbleTriggers ? "tetikler" : null, caps.Body ? "saplar" : null }.Where(x => x != null));
            CalibQuestion.Text = $"{caps.Mode} modu · {parts}\n{plan.Count} deneme, yaklaşık {Math.Ceiling(plan.Count * 8 / 60.0)} dakika.\n" +
                                 "Kolu oyun oynar gibi iki elinle tut. Seçenekler her denemede değişir; bazen iki yer birden titrer.\n" +
                                 "Hissettin ama yerini ayıramadıysan Ⓨ = Orta. Tekrar çalmak için ⧉.\nHazır olunca Ⓐ";
            if (await AwaitCalibAnswerAsync(token) == CalibQuit) return;
            for (int i = 0; i < plan.Count; i++)
            {
                var t = plan[i];
                int replays = 0, answer;
                double ms;
                while (true)
                {
                    await PlayCalibTrialAsync(rig, t, $"Deneme {i + 1}/{plan.Count}", token);
                    CalibQuestion.Text = t.Question;
                    ShowCalibOptions(t.Options);
                    var sw = Stopwatch.StartNew();
                    do answer = await AwaitCalibAnswerAsync(token);
                    while (answer >= t.Options.Count);          // Y on a 3-option trial: no such answer, keep waiting
                    ms = sw.Elapsed.TotalMilliseconds;
                    if (answer != CalibReplay) break;
                    replays++;
                }
                if (answer == CalibQuit) break;
                results.Add(new CalResult(t, answer, ms, replays));
                ShowCalibOptions(null);
                await Task.Delay(400, token);
            }
            Save();
            CalibProgress.Text = "Bitti";
            CalibQuestion.Text = results.Count > 0 ? "Sonuçlar kaydedildi. Kapatmak için Ⓐ" : "Hiç cevap yok. Kapatmak için Ⓐ";
            await AwaitCalibAnswerAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { NoteError("Kalibrasyon", ex); CalibStatus.Text = "Kalibrasyon hatası: " + ex.Message; }
        finally
        {
            try { Save(); } catch (Exception ex) { NoteError("Kalibrasyon kaydı", ex); }
            rig?.Dispose();
            CalibPanel.Visibility = Visibility.Collapsed;
            _busy = false;
            SetTestButtons(true);
        }
    }


    // ───────────────────────── Test: XInput (classic) + A/B ─────────────────────────

    private async Task RunXInputTestAsync(HapticTestChannel? side)
    {
        if (_busy || _starting) return;
        _busy = true;
        var token = BeginTest();
        SensaAskPanel.Visibility = Visibility.Collapsed;
        string label = side == HapticTestChannel.Left ? "Sol" : side == HapticTestChannel.Right ? "Sağ" : "İki";
        try
        {
            bool ok = side is { } s1 ? await _rumble.TestChannelAsync(s1, token) : await _rumble.TestAsync();
            SensaTestStatus.Text = ok
                ? "Xbox · " + label + " motor komutu gönderildi. Hissetmediysen Ayarlar'dan kontrolcü yuvasını değiştir."
                : "Xbox kontrolcüsü bulunamadı. Kolun bağlı ve açık olduğunu, Ayarlar'daki yuvanın doğru olduğunu kontrol et.";
        }
        catch (OperationCanceledException) { SensaTestStatus.Text = "Test durduruldu."; }
        catch (Exception ex) { NoteError("XInput test", ex); SensaTestStatus.Text = ex.Message; }
        finally
        {
            _busy = false;
            SetTestButtons(true);
        }
    }

    // ───────────────────────── Ayarlar ─────────────────────────

    private void SelectLevelPreset(int percent)
    {
        RadioButton best = Level100;
        int bestDiff = int.MaxValue;
        foreach (var rb in new[] { Level25, Level50, Level75, Level100 })
        {
            int diff = Math.Abs(int.Parse((string)rb.Tag) - percent);
            if (diff < bestDiff) { bestDiff = diff; best = rb; }
        }
        best.IsChecked = true;
    }

    private void Level_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not RadioButton { Tag: string tag }) return;
        int next = HapticOutputLevel.Limit(int.Parse(tag));
        _settings.OutputLevelPercent = next;
        _rumble.OutputLevelPercent = next;
        _bridge.OutputLevelPercent = next;
        _xboxAudio?.SetXboxOutputLevel(next);
        if (_combinedXbox != null) _combinedXbox.OutputLevel = next;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Output level", ex); }
    }

    private void AudioSync_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not RadioButton { Tag: string tag }) return;
        int ms = int.Parse(tag);
        _settings.AudioSyncDelayMs = ms;
        AudioHapticsBridge.SyncDelaySetting = ms;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Audio sync", ex); }
        DiagnosticsService.Info("Audio sync delay setting " + ms + " ms.");
        if (_run == RunState.Audio) { StopAll(); _ = EnsureModeRunningAsync(); }   // apply now
        UpdateAudioSyncStatus();
    }

    private void SettingsView_Checked(object sender, RoutedEventArgs e)
    {
        if (SettingsBasicPanel == null) return;
        bool advanced = SettingsAdvancedTab.IsChecked == true;
        SettingsBasicPanel.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
        SettingsAdvancedPanel.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        if (advanced) { UpdateAudioSyncStatus(); UpdateOutputMethodStatus(); }
    }

    /// <summary>Another Series pad type: saved, and a running virtual pad is recreated (the plan's profile changes).
    /// The game sees it only after its own restart.</summary>
    private void SeriesType_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || SeriesTypeCombo.SelectedValue is not string profile || profile == OutputMatrix.SeriesProfile) return;
        OutputMatrix.SeriesProfile = profile;
        _settings.XboxSeriesProfile = OutputMatrix.SeriesProfile;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Series kol türü", ex); }
        DiagnosticsService.Info("Xbox Series pad type: " + OutputMatrix.SeriesProfile + ".");
        if (_output == GameOutput.XboxSeries) ApplyOutputToControls();   // VirtualProfile changed: restarts the pad
    }

    /// <summary>Settings: which Xbox-mode Wolverine instances are on WinUSB / dc1-controller and the GIP pipe state.</summary>
    private void RefreshDirectModeStatus()
    {
        try
        {
            var inst = DirectModeDriver.Instances();
            var present = inst.FindAll(i => i.Present);
            string list = present.Count == 0 ? "Xbox modunda bağlı Wolverine yok"
                : string.Join(" · ", present.ConvertAll(i => (i.Id.EndsWith("0001") ? "kablosuz adaptör" : "kablo") + ": " +
                    (i.Service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase) ? "WinUSB (doğrudan mod)" : i.Service)));
            int recorded = DirectModeDriver.LoadState().Count;
            // direct mode feeds RW3's virtual pads (Xbox 360 / Series / PS4 / DualSense); the pad itself ("Physical")
            // reads XInput, which a WinUSB pad does not have
            bool needsVirtualPad = present.Exists(i => i.Service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase)) &&
                _output is GameOutput.Physical;
            DirectModeStatus.Text = (needsVirtualPad ? "⚠ Doğrudan modda oyun kolu RW3'ün sanal kolundan görür: ana sayfada Xbox Series, DualSense, Xbox 360 veya PS4 seç. · " : "") +
                list + (recorded > 0 ? $" · kayıtlı {recorded} geçiş" : "") +
                (WinUsbGipTransport.Shared.IsOpen ? " · GIP borusu: " + WinUsbGipTransport.Shared.Summary : "");
            bool loginBridge = LoginBridgeTask.IsInstalled();
            LoginBridgeCheckbox.IsChecked = loginBridge;
            if (loginBridge) DirectModeStatus.Text += " · giriş ekranı köprüsü kurulu";
        }
        catch (Exception ex) { DirectModeStatus.Text = "Durum okunamadı: " + ex.Message; }
    }

    // Login bridge (docs/WINUSB_DIRECT_MODE.md, "Sign-in screen"): the pad on the Windows sign-in screen in direct mode.
    // A checkbox under "Windows açılınca arka planda başlat" (user, 2026-11-23); Click, so setting IsChecked from code
    // (startup, status refresh) never installs or removes anything.
    private async void LoginBridgeCheckbox_Click(object sender, RoutedEventArgs e)
    {
        bool want = LoginBridgeCheckbox.IsChecked == true;
        LoginBridgeCheckbox.IsEnabled = false;
        try
        {
            if (!VirtualDualSenseBridge.IsElevated)
            {
                System.Windows.MessageBox.Show(this, "Yönetici izni gerekli: önce Xbox Series ya da DualSense çıkışını seç (RW3 yönetici olarak yeniden açılır), sonra tekrar dene.",
                    "RW3 · Giriş ekranı", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string nl = Environment.NewLine;
            if (want)
            {
                var answer = System.Windows.MessageBox.Show(this,
                    "Kol Windows giriş ekranında da çalışsın mı? (doğrudan mod)" + nl + nl +
                    "• Windows açılırken SYSTEM yetkisiyle, pencere açmadan küçük bir RW3 köprüsü başlar: kolu okur ve sanal Xbox kolu oluşturur, giriş ekranında kolla PIN / şifre girebilirsin." + nl +
                    "• Oturum açıp RW3 başlayınca köprü kolu RW3'e bırakır; RW3 ya da oturum kapanınca kolu geri alır." + nl +
                    "• Köprü yalnızca yöneticilerin değiştirebildiği klasöre kopyalanır ve oradan çalışır:" + nl + "  " + LoginBridgeTask.InstallDir + nl + nl +
                    "Kapatmak için kutunun işaretini kaldır: görev ve kopya silinir.",
                    "RW3 · Giriş ekranı", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;
                var (_, msg) = await Task.Run(LoginBridgeTask.Install);
                DirectModeStatus.Text = msg;
            }
            else
            {
                if (System.Windows.MessageBox.Show(this, "Giriş ekranı köprüsü kaldırılsın mı? Görev ve " + LoginBridgeTask.InstallDir + " silinir.",
                        "RW3 · Giriş ekranı", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                var (_, msg) = await Task.Run(LoginBridgeTask.Uninstall);
                DirectModeStatus.Text = msg;
            }
        }
        finally
        {
            LoginBridgeCheckbox.IsChecked = await Task.Run(LoginBridgeTask.IsInstalled);   // what is really there
            LoginBridgeCheckbox.IsEnabled = true;
        }
    }

    private async void DirectModeInstall_Click(object sender, RoutedEventArgs e)
    {
        if (!VirtualDualSenseBridge.IsElevated)
        {
            DirectModeStatus.Text = "Yönetici izni gerekli: önce Xbox Series kolunu seç (RW3 yönetici olarak yeniden açılır), sonra tekrar bas.";
            return;
        }
        var present = DirectModeDriver.Instances().FindAll(i => i.Present);
        if (present.Count == 0) { DirectModeStatus.Text = "Kolu Xbox modunda bağla (kablo ya da kablosuz adaptör)."; return; }
        string nl = Environment.NewLine;
        var answer = System.Windows.MessageBox.Show(this,
            "Doğrudan mod kurulsun mu?" + nl + nl +
            "• Wolverine Windows'un Xbox sürücüsünden alınıp Microsoft'un WinUSB sürücüsüne geçer: " + string.Join(", ", present.ConvertAll(i => i.Id)) + nl +
            "• Oyunlar kolu yalnızca RW3'ün sanal kolu olarak görür; RW3 kapalıyken kol çalışmaz." + nl +
            "• Razer Synapse ve Xbox Aksesuarları kolu görmez; Xbox tuşu Windows'ta Game Bar açmaz." + nl + nl +
            "Geri almak için: Ayarlar → Doğrudan modu kaldır (ya da docs/WINUSB_DIRECT_MODE.md'deki elle geri alma).",
            "RW3 · Doğrudan mod", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        DirectModeStatus.Text = "Kuruluyor…";
        StopAll();
        // never wait on Windows' device manager without a limit (2026-11-22: a stuck PnP call kept RW3 and shutdown hanging)
        var install = Task.Run(DirectModeDriver.Install);
        if (await Task.WhenAny(install, Task.Delay(30_000)) != install)
        {
            WinUsbGipTransport.Suspended = true;
            DirectModeStatus.Text = "Windows sürücü değişikliğini 30 sn içinde bitiremedi. Kolu tutan uygulamaları (Ubisoft Connect, Steam, tarayıcı) kapatıp bilgisayarı yeniden başlat; sonra Ayarlar'dan durumu kontrol et.";
            DiagnosticsService.Info("Direct mode install: timed out after 30 s.");
            return;
        }
        var (ok, msg) = await install;
        if (!ok) WinUsbGipTransport.Suspended = true;   // half-switched instance: do not open it until a restart
        DiagnosticsService.Info("Direct mode install: " + (ok ? "ok" : "FAILED") + " · " + msg.Replace(nl, " | "));
        RefreshDirectModeStatus();
        System.Windows.MessageBox.Show(this, (ok ? "Doğrudan mod kuruldu." + nl + nl + "Kolu çıkarıp tak; RW3 kolu kendi bağlantısıyla açar." : "Doğrudan mod kurulamadı:") + nl + nl + msg,
            "RW3 · Doğrudan mod", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        _orch.ResetRetry();
        _ = EnsureModeRunningAsync();
    }

    private async void DirectModeRemove_Click(object sender, RoutedEventArgs e)
    {
        if (!VirtualDualSenseBridge.IsElevated)
        {
            DirectModeStatus.Text = "Yönetici izni gerekli: önce Xbox Series kolunu seç (RW3 yönetici olarak yeniden açılır), sonra tekrar bas. Ya da docs/WINUSB_DIRECT_MODE.md'deki elle geri alma.";
            return;
        }
        if (System.Windows.MessageBox.Show(this, "Doğrudan mod kaldırılsın mı? Kol Windows'un Xbox sürücüsüne geri döner.", "RW3 · Doğrudan mod",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        string nl = Environment.NewLine;
        DirectModeStatus.Text = "Kaldırılıyor…";
        StopAll();
        // no part of RW3 may reopen the pad's WinUSB handle while Windows uninstalls it (it vetoes the removal)
        WinUsbGipTransport.Suspended = true;
        WinUsbGipTransport.Shared.Close();
        await Task.Delay(500);
        // the login bridge (SYSTEM) may hold the pad, and without direct mode it has nothing to do: remove it first
        if (await Task.Run(LoginBridgeTask.IsInstalled))
            DiagnosticsService.Info("Direct mode remove: " + (await Task.Run(LoginBridgeTask.Uninstall)).Message);
        var remove = Task.Run(DirectModeDriver.Remove);
        if (await Task.WhenAny(remove, Task.Delay(30_000)) != remove)
        {
            DirectModeStatus.Text = "Windows kaldırmayı 30 sn içinde bitiremedi. Kolu tutan uygulamaları kapatıp bilgisayarı yeniden başlat: kol Windows'un sürücüsüne döner.";
            DiagnosticsService.Info("Direct mode remove: timed out after 30 s.");
            return;
        }
        var (ok, msg) = await remove;
        DiagnosticsService.Info("Direct mode remove: " + (ok ? "ok" : "FAILED") + " · " + msg.Replace(nl, " | "));
        RefreshDirectModeStatus();
        System.Windows.MessageBox.Show(this, (ok ? "Doğrudan mod kaldırıldı." : "Kaldırma tamamlanamadı:") + nl + nl + msg +
            (ok ? "" : nl + nl + "Elle geri alma: Aygıt Yöneticisi → Evrensel Seri Veri Yolu aygıtları → WinUsb Device → Aygıtı kaldır, sonra kolu çıkarıp tak."),
            "RW3 · Doğrudan mod", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Error);
        _orch.ResetRetry();
        _ = EnsureModeRunningAsync();
    }

    private void XboxStrictHide_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not System.Windows.Controls.CheckBox box) return;
        bool on = box.IsChecked == true;
        XboxStrictHide.IsChecked = on;
        if (_settings.XboxStrictHide == on) return;
        _settings.XboxStrictHide = on;
        VirtualDualSenseBridge.StrictHide = on;   // the virtual DualSense switches its input path on the next loop;
                                                  // the virtual Xbox pad (audio panel) reads it at its next start
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("GameInput gizleme", ex); }
        DiagnosticsService.Info("Xbox mode strict hide (pad hidden from GameInput too): " + _settings.XboxStrictHide + ".");
    }

    /// <summary>One setting shown in both panels; applies live (read per 5 ms block).</summary>
    private void RumbleFallback_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not System.Windows.Controls.CheckBox box) return;
        bool on = box.IsChecked == true;
        AudioRumbleFallback.IsChecked = NativeRumbleFallback.IsChecked = on;
        if (_settings.XboxRumbleFallback == on) return;
        _settings.XboxRumbleFallback = on;
        ControllerFocusGuard.FallbackEnabled = on;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Rumble yedeği", ex); }
        DiagnosticsService.Info("Xbox-mode rumble fallback while a browser/Electron app is in front: " + on + ".");
    }

    private void NativeMelody_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        AudioMelody.IsChecked = NativeMelody.IsChecked;   // one setting: the audio panel's handler applies it
    }

    private void AudioMelody_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        NativeMelody.IsChecked = AudioMelody.IsChecked;
        int method = AudioMelody.IsChecked == true ? (int)SensaOutputMethod.Melody : (int)SensaOutputMethod.Standard;
        if (method == _settings.OutputMethod) return;
        ((SensaOutputMethod)method == SensaOutputMethod.Melody ? MethodMelody : MethodStandard).IsChecked = true;   // applies through OutputMethod_Checked
    }

    private void OutputMethod_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not RadioButton { Tag: string tag }) return;
        int method = int.Parse(tag);
        AudioMelody.IsChecked = method == (int)SensaOutputMethod.Melody;
        NativeMelody.IsChecked = method == (int)SensaOutputMethod.Melody;
        if (method == _settings.OutputMethod) return;
        if (_busy || _starting)
        {
            ((SensaOutputMethod)_settings.OutputMethod switch
                { SensaOutputMethod.Hybrid => MethodHybrid, SensaOutputMethod.Multiband => MethodMultiband, SensaOutputMethod.Melody => MethodMelody, _ => MethodStandard }).IsChecked = true;
            return;
        }
        StopAll();
        _bridge.OutputMethod = (SensaOutputMethod)method;
        _settings.OutputMethod = method;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Output method", ex); }
        DiagnosticsService.Info("Wolverine output method: " + (SensaOutputMethod)method + ".");
        UpdateOutputMethodStatus();
        _ = EnsureModeRunningAsync();
    }

    private void Transport_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not RadioButton { Tag: string tag }) return;
        int transport = int.Parse(tag);
        if (transport == _settings.Transport) return;
        if (_busy || _starting) { (_settings.Transport == 1 ? TransportDirect : TransportSynapse).IsChecked = true; return; }
        StopAll();
        _bridge.Transport = (SensaTransport)transport;
        _settings.Transport = transport;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Transport", ex); }
        DiagnosticsService.Info("Sensa transport: " + (SensaTransport)transport + ".");
        UpdateOutputMethodStatus();
        _ = EnsureModeRunningAsync();
    }

    private void UpdateTransportStatus()
    {
        if (TransportStatus == null) return;
        if (_settings.Transport == 1 || _bridge.TransportFallbackReason != null)
        {
            var paths = SensaHidTransport.Candidates();
            string prefix = _settings.Transport == 1 ? "" : "Synapse seçili ama kullanılamıyor (" + _bridge.TransportFallbackReason + ") → ";
            TransportStatus.Text = prefix + (paths.Count > 0
                ? "Doğrudan USB: Wolverine bulundu" + (_bridge.DirectFramesSent > 0 ? $" • {_bridge.DirectFramesSent} kare gönderildi" : "") + "."
                : "Doğrudan USB: Wolverine bulunamadı. Kolu USB kablosu ya da kendi alıcısıyla bağla ve PC modunda olduğundan emin ol.");
        }
        else
        {
            bool attached = SynapseSensaCheck.LooksAttached(out string detail);
            TransportStatus.Text = attached ? "Synapse yolu: " + detail
                : "Synapse kolu titreşim servisine bağlamamış görünüyor (" + detail + "). Synapse'te Wolverine'in Sensa sayfasını aç ya da Doğrudan USB'yi seç.";
        }
    }

    private void UpdateOutputMethodStatus()
    {
        UpdateTransportStatus();
        var (multi, standard) = _bridge.HybridFrames;
        OutputMethodStatus.Text = (SensaOutputMethod)_settings.OutputMethod switch
        {
            SensaOutputMethod.Hybrid => "Hibrit açık" + (multi + standard > 0 ? $" • son çalışmada karelerin %{100.0 * multi / (multi + standard):F0}'i çok bantlı" : "") + ".",
            SensaOutputMethod.Multiband => "Çok bantlı açık: kısa vuruşlar zayıf hissedilebilir.",
            SensaOutputMethod.Melody => "Melodi (önerilen): her elde bas + oktav katlanmış melodi, nokta başına frekans. Perdesiz güçlü vuruşlarda o el Standart'a geçer. Frekans filtresi bu sırada tam bant kullanılır.",
            _ => "Standart: tek ton, en keskin vuruşlar. Önerilen: Melodi."
        };
    }

    private void UpdateAudioSyncStatus()
    {
        try
        {
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            var dev = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            bool bt = AudioHapticsBridge.IsBluetooth(dev);
            int ms = AudioSyncDelay.Resolve(_settings.AudioSyncDelayMs, bt);
            AudioSyncStatus.Text = "Çıkış: " + dev.FriendlyName + (bt ? " (Bluetooth)" : "") + " → +" + ms + " ms";
        }
        catch { AudioSyncStatus.Text = ""; }
    }

    private void DeviceSlot_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || DeviceSlotCombo.SelectedIndex < 0) return;
        int slot = DeviceSlotCombo.SelectedIndex - 1;
        _settings.PreferredXInputSlot = slot;
        _rumble.PreferredIndex = slot;
        if (_run == RunState.Audio) StopAll(); // never keep writing rumble to a changed target
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("XInput slot", ex); }
        DiagnosticsService.Info("User selected XInput slot: " + (slot < 0 ? "auto" : slot.ToString()));
    }

    private void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        try { StartupService.SetEnabled(AutostartCheckbox.IsChecked == true); }
        catch (Exception ex)
        {
            NoteError("Autostart", ex);
            System.Windows.MessageBox.Show(this, ex.Message, "Otomatik başlatma", MessageBoxButton.OK, MessageBoxImage.Warning);
            AutostartCheckbox.IsChecked = StartupService.IsEnabled;
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        UpdateStatusText.Text = "Kontrol ediliyor…";
        DownloadUpdateButton.Visibility = Visibility.Collapsed;
        try
        {
            _availableUpdate = await _updates.CheckAsync();
            if (_availableUpdate == null)
                UpdateStatusText.Text = "En güncel sürümü kullanıyorsun.";
            else
            {
                UpdateStatusText.Text = "Yeni sürüm var: v" + _availableUpdate.Version;
                DownloadUpdateButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) { NoteError("Release check", ex); UpdateStatusText.Text = "Kontrol edilemedi: " + ex.Message; }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null) return;
        DownloadUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = "İndiriliyor ve SHA256 doğrulanıyor…";
        try
        {
            var file = await _updates.DownloadVerifiedAsync(_availableUpdate);
            UpdateStatusText.Text = "İndirildi ve doğrulandı.";
            if (_availableUpdate.IsPortable)
            {
                System.Windows.MessageBox.Show(this,
                    "Taşınabilir sürüm İndirilenler klasörüne kaydedildi. Uygulamadan çıkıp ZIP'i yeni bir klasöre aç.",
                    "Güncelleme", MessageBoxButton.OK, MessageBoxImage.Information);
                OpenPath(Path.GetDirectoryName(file)!);
            }
            else if (System.Windows.MessageBox.Show(this,
                         "Kurulum dosyası doğrulandı. Uygulamadan çıkıp kurulsun mu?",
                         "Güncelleme", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                OpenPath(file);
                ExitCompletely();
            }
        }
        catch (Exception ex) { NoteError("Release download", ex); UpdateStatusText.Text = "Başarısız: " + ex.Message; }
        finally { DownloadUpdateButton.IsEnabled = true; }
    }

    private void CopyStatus_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var snap = _rumble.Snapshot();
            string report = "RW3 Pro Haptics Diagnostics\n" +
                "Timestamp: " + DateTimeOffset.Now.ToString("O") + "\n" +
                "Version: " + UpdateService.InstalledVersion + "\n" +
                "Mode: " + _settings.Mode + " | Running: " + _run + "\n" +
                "OutputLevelPercent: " + _settings.OutputLevelPercent + "\n" +
                "NativeGainPercent: " + _settings.NativeGainPercent + " | EngineTickHz: " + _bridge.EngineTickHz.ToString("F0") + "\n" +
                "SensaStatus: " + _bridge.SensaStatus + "\n" +
                "SourceStatus: " + _bridge.SourceStatus + " (" + (_bridge.SourceName ?? "none") + ")\n" +
                "UserFeel Wolverine: " + FeelText(false) + "\n" +
                "UserFeel DualSense: " + FeelText(true) + "\n" +
                "AudioCallbacks: " + snap.Callbacks + " | XInputAccepted: " + snap.OutputAccepted + "\n" +
                "Performance: " + ResourceText.Text + "\n" +
                "NativeGameAuthoredPcmVerified: false\n" +
                "NativeOutput: v2 parametric stream (33 ms frames; amplitude/frequency/transients), not the DualSense waveform\n" +
                "LastProblem: " + (_lastErrorNoted ?? "none") + "\n";
            System.Windows.Clipboard.SetText(report);
            DiagnosticsText.Text = "Rapor panoya kopyalandı.";
        }
        catch (Exception ex) { NoteError("Copy diagnostics", ex); }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(DiagnosticsService.LogFile)) DiagnosticsService.Info("Log viewed.");
            OpenPath(DiagnosticsService.LogFile);
        }
        catch (Exception ex) { NoteError("Open log", ex); }
    }

    private void Github_Click(object sender, RoutedEventArgs e) => OpenPath("https://github.com/skonyd/rw3pronativedshaptics");

    // ───────────────────────── helpers ─────────────────────────

    private static void OpenPath(string target) =>
        Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });

    private void SetAudioPriority(bool enabled)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = enabled ? ProcessPriorityClass.BelowNormal
                : (_originalPriority ?? ProcessPriorityClass.Normal);
        }
        catch (Exception ex) { DiagnosticsService.Error("Process priority", ex); }
    }

    private void NoteError(string where, Exception ex)
    {
        _lastErrorNoted = where + ": " + ex.Message;
        DiagnosticsService.Error(where, ex);
    }

    // ───────────────────────── RGB (Chroma Class 0x0F) & Battery (Class 0x07) ─────────────────────────

    private bool _rgbUpdating;
    private bool _batteryQuerying;
    private DispatcherTimer? _rgbDebounceTimer;

    private async Task RefreshBatteryAsync()
    {
        if (_batteryQuerying || BatteryBadgeText == null) return;
        _batteryQuerying = true;
        try
        {
            int slot = _settings.PreferredXInputSlot;
            var status = await Task.Run(() => WolverineLightingAndBattery.QueryBattery(slot));
            BatteryBadgeText.Text = status.Label;
            BatteryBadge.ToolTip = !status.Available
                ? "Kol bağlı değil"
                : status.Percent < 0
                    ? $"Kaynak: {status.Source} • Xbox modunda Windows GIP sürücüsü pil yanıt paketini (0x10) uygulamaya iletmez; tam %1–100 pil yüzdesi PC modunda (Razer HID 07/80) okunur."
                    : $"Kaynak: {status.Source} • Seviye: %{status.Percent}" + (status.IsCharging ? " (Şarj oluyor / Kablolu)" : " (Kablosuz / Pil)");
            BatteryBadgeDot.Fill = !status.Available ? MutedBrush
                : status.IsCharging || status.Percent >= 40 || status.Percent < 0 ? GoodBrush
                : status.Percent >= 20 ? WarnBrush : BadBrush;
        }
        catch { }
        finally { _batteryQuerying = false; }
    }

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

    private void InitializeRgbUi()
    {
        _rgbUpdating = true;
        try
        {
            if (!Enum.IsDefined(_settings.RgbEffect)) _settings.RgbEffect = ChromaEffect.Spectrum;
            RgbBrightnessSlider.Value = Math.Clamp(_settings.RgbBrightnessPercent, 0, 100);
            var (r1, g1, b1) = ParseHexColor(_settings.RgbColor1Hex, (0, 255, 0));
            var (r2, g2, b2) = ParseHexColor(_settings.RgbColor2Hex, (0, 162, 255));
            RgbR1Slider.Value = r1; RgbG1Slider.Value = g1; RgbB1Slider.Value = b1;
            RgbR2Slider.Value = r2; RgbG2Slider.Value = g2; RgbB2Slider.Value = b2;
            (_settings.RgbBreathingMode switch { 0 => RgbModeRandom, 2 => RgbMode2Color, _ => RgbMode1Color }).IsChecked = true;
            (_settings.RgbWaveDirection == 2 ? RgbDirRightLeft : RgbDirLeftRight).IsChecked = true;
            (Math.Clamp(_settings.RgbSpeed, 1, 3) switch { 1 => RgbSpeed1, 3 => RgbSpeed3, _ => RgbSpeed2 }).IsChecked = true;
            RgbSaveToProfileCheck.IsChecked = _settings.RgbSaveToPad;
            EffectRadio(_settings.RgbEffect).IsChecked = true;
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
        ChromaEffect.Off => RgbEffOff,
        ChromaEffect.Static => RgbEffStatic,
        ChromaEffect.Wave => RgbEffWave,
        ChromaEffect.Breathing => RgbEffBreathing,
        ChromaEffect.Reactive => RgbEffReactive,
        ChromaEffect.Starlight => RgbEffStarlight,
        _ => RgbEffSpectrum
    };

    private void RgbSaveToPad_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating) return;
        _settings.RgbSaveToPad = RgbSaveToProfileCheck.IsChecked == true;
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void UpdateRgbPreviewUi()
    {
        if (RgbPreviewGlow == null) return;
        var eff = _settings.RgbEffect;
        int br = _settings.RgbBrightnessPercent;
        var (r1, g1, b1) = ((byte)RgbR1Slider.Value, (byte)RgbG1Slider.Value, (byte)RgbB1Slider.Value);
        var (r2, g2, b2) = ((byte)RgbR2Slider.Value, (byte)RgbG2Slider.Value, (byte)RgbB2Slider.Value);
        RgbColor1Swatch.Background = new SolidColorBrush(Color.FromRgb(r1, g1, b1));
        RgbColor2Swatch.Background = new SolidColorBrush(Color.FromRgb(r2, g2, b2));

        bool hasColorMode = eff is ChromaEffect.Breathing or ChromaEffect.Starlight;
        RgbColorModePanel.Visibility = hasColorMode ? Visibility.Visible : Visibility.Collapsed;
        if (RgbColorModeTitle != null) RgbColorModeTitle.Text = eff == ChromaEffect.Starlight ? "Yıldız Işığı Renk Modu" : "Nefes Alma Renk Modu";
        RgbDirectionPanel.Visibility = eff == ChromaEffect.Wave ? Visibility.Visible : Visibility.Collapsed;
        RgbSpeedPanel.Visibility = eff is ChromaEffect.Wave or ChromaEffect.Reactive or ChromaEffect.Starlight ? Visibility.Visible : Visibility.Collapsed;

        bool needsColor1 = eff is ChromaEffect.Static or ChromaEffect.Reactive ||
                           (hasColorMode && _settings.RgbBreathingMode is 1 or 2);
        bool needsColor2 = hasColorMode && _settings.RgbBreathingMode == 2;
        RgbColorsPanel.Visibility = needsColor1 ? Visibility.Visible : Visibility.Collapsed;
        RgbColor2Box.Visibility = needsColor2 ? Visibility.Visible : Visibility.Collapsed;

        Color previewColor = eff switch
        {
            ChromaEffect.Off => Color.FromRgb(0x1A, 0x22, 0x34),
            ChromaEffect.Spectrum or ChromaEffect.Wave => Color.FromRgb(0x00, 0xE5, 0xFF),
            _ when hasColorMode && _settings.RgbBreathingMode == 0 => Color.FromRgb(0xA8, 0x00, 0xFF),
            _ => Color.FromRgb(r1, g1, b1)
        };
        RgbPreviewGlow.Background = new SolidColorBrush(previewColor);
        RgbPreviewGlow.Opacity = eff == ChromaEffect.Off ? 0.35 : Math.Max(0.25, br / 100.0);

        string effName = eff switch
        {
            ChromaEffect.Off => "Kapalı (Off)",
            ChromaEffect.Static => "Sabit (Static)",
            ChromaEffect.Spectrum => "Spektrum Döngüsü",
            ChromaEffect.Wave => _settings.RgbWaveDirection == 2 ? "Dalga (Sağ → Sol)" : "Dalga (Sol → Sağ)",
            ChromaEffect.Breathing => _settings.RgbBreathingMode switch { 0 => "Nefes Alma (Rastgele)", 2 => "Nefes Alma (İki Renk)", _ => "Nefes Alma (Tek Renk)" },
            ChromaEffect.Reactive => "Tepkili",
            ChromaEffect.Starlight => _settings.RgbBreathingMode switch { 0 => "Yıldız Işığı (Rastgele)", 2 => "Yıldız Işığı (İki Renk)", _ => "Yıldız Işığı (Tek Renk)" },
            _ => eff.ToString()
        };
        RgbPreviewTitle.Text = $"{effName} • Parlaklık %{br}";
        RgbQuickOffBtn.Content = eff == ChromaEffect.Off ? "☀  Işıkları Aç" : "⏻  Işıkları Kapat";
        RgbQuickOffBtn.Background = new SolidColorBrush(eff == ChromaEffect.Off ? Color.FromRgb(0x1D, 0x4D, 0x38) : Color.FromRgb(0x4D, 0x1D, 0x24));
    }

    private ChromaEffect _lastNonOffRgbEffect = ChromaEffect.Spectrum;

    private void RgbQuickOff_Click(object sender, RoutedEventArgs e) => ToggleRgbPower();

    private void ToggleRgbPower()
    {
        if (_settings.RgbEffect != ChromaEffect.Off)
        {
            _lastNonOffRgbEffect = _settings.RgbEffect;
            RgbEffOff.IsChecked = true;
        }
        else
        {
            var restore = _lastNonOffRgbEffect == ChromaEffect.Off ? ChromaEffect.Spectrum : _lastNonOffRgbEffect;
            EffectRadio(restore).IsChecked = true;
        }
    }

    private void CycleRgbEffect()
    {
        ChromaEffect[] order = [ChromaEffect.Spectrum, ChromaEffect.Wave, ChromaEffect.Breathing, ChromaEffect.Starlight, ChromaEffect.Reactive, ChromaEffect.Static, ChromaEffect.Off];
        int idx = Array.IndexOf(order, _settings.RgbEffect);
        var next = order[(idx + 1) % order.Length];
        EffectRadio(next).IsChecked = true;
    }

    private void RgbEffect_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out ChromaEffect eff)) return;
        if (eff != ChromaEffect.Off) _lastNonOffRgbEffect = eff;
        _settings.RgbEffect = eff;
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void RgbBrightness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _rgbUpdating) return;
        _settings.RgbBrightnessPercent = (int)e.NewValue;
        ScheduleSaveAndApplyRgb(immediate: false);
    }

    private void RgbOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _rgbUpdating) return;
        _settings.RgbBreathingMode = RgbModeRandom.IsChecked == true ? 0 : RgbMode2Color.IsChecked == true ? 2 : 1;
        _settings.RgbWaveDirection = RgbDirRightLeft.IsChecked == true ? 2 : 1;
        _settings.RgbSpeed = RgbSpeed1.IsChecked == true ? 1 : RgbSpeed3.IsChecked == true ? 3 : 2;
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void RgbSwatch1_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string hex }) return;
        var (r, g, b) = ParseHexColor(hex, (0, 255, 0));
        _rgbUpdating = true;
        try { RgbR1Slider.Value = r; RgbG1Slider.Value = g; RgbB1Slider.Value = b; }
        finally { _rgbUpdating = false; }
        if (_settings.RgbEffect is ChromaEffect.Off or ChromaEffect.Spectrum or ChromaEffect.Wave)
        {
            _rgbUpdating = true;
            try { RgbEffStatic.IsChecked = true; _settings.RgbEffect = ChromaEffect.Static; }
            finally { _rgbUpdating = false; }
        }
        ScheduleSaveAndApplyRgb(immediate: true);
    }

    private void RgbSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _rgbUpdating) return;
        ScheduleSaveAndApplyRgb(immediate: false);
    }

    private void RgbApply_Click(object sender, RoutedEventArgs e) => ScheduleSaveAndApplyRgb(immediate: true);

    private void ScheduleSaveAndApplyRgb(bool immediate)
    {
        var c1 = ((byte)RgbR1Slider.Value, (byte)RgbG1Slider.Value, (byte)RgbB1Slider.Value);
        var c2 = ((byte)RgbR2Slider.Value, (byte)RgbG2Slider.Value, (byte)RgbB2Slider.Value);
        _settings.RgbColor1Hex = $"#{c1.Item1:X2}{c1.Item2:X2}{c1.Item3:X2}";
        _settings.RgbColor2Hex = $"#{c2.Item1:X2}{c2.Item2:X2}{c2.Item3:X2}";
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
        var c1 = ((byte)RgbR1Slider.Value, (byte)RgbG1Slider.Value, (byte)RgbB1Slider.Value);
        var c2 = ((byte)RgbR2Slider.Value, (byte)RgbG2Slider.Value, (byte)RgbB2Slider.Value);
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
                if (RgbStatusText != null)
                {
                    RgbStatusText.Text = (ok ? "✓ " : "⚠ ") + msg;
                    RgbStatusText.Foreground = ok ? GoodBrush : WarnBrush;
                }
            });
        });
    }

    // ───────────────────────── Kısayollar (Shortcuts) ─────────────────────────

    private readonly ControllerShortcutTracker _shortcutTracker = new();
    private bool _capturingPadShortcut;
    private bool _capturingKeyShortcut;
    private ushort _capturedPadPeakMask;
    private ushort _draftPadButtons = (ushort)(XInputHaptics.ButtonView | XInputHaptics.ButtonDpadUp);
    private int _draftHoldMs = ControllerShortcutTracker.MinHoldMs;
    private int _draftKeyModifiers = ShortcutManager.ModControl | ShortcutManager.ModAlt;
    private int _draftVirtualKey = 0x4D; // 'M'
    private HwndSource? _hwndSource;
    private readonly List<int> _registeredHotkeyIds = new();
    private const int WmHotkey = 0x0312;
    private const int HotkeyBaseId = 0x5257;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private sealed record ShortcutActionOption(ShortcutAction Action, string Label);
    private sealed record RemapTargetOption(RemapTarget Target, string Label);

    private MButtonId _selectedMButton = MButtonId.M3;
    private bool _profileUiUpdating;
    private ushort _lastVisualPressedButtons = ushort.MaxValue;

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
        UpdateShortcutDraftDisplay();
        RefreshUserShortcutsList();
        InitializeProfilesAndVisualUi();
    }

    // ───────────────────────── Profiller, M1–M6 Atama & Kontrolcü Görseli ─────────────────────────

    private void InitializeProfilesAndVisualUi()
    {
        if (_settings.ControllerProfiles == null || _settings.ControllerProfiles.Count < 4)
        {
            _settings.ControllerProfiles = WolverineRemapAndProfiles.CreateDefaultProfiles();
            try { _store.Save(_settings); } catch { }
        }
        _settings.ActiveProfileSlot = Math.Clamp(_settings.ActiveProfileSlot, 1, 4);

        _profileUiUpdating = true;
        try
        {
            RemapTargetCombo.ItemsSource = WolverineRemapAndProfiles.AllTargets
                .Select(t => new RemapTargetOption(t, WolverineRemapAndProfiles.TargetFullLabel(t)))
                .ToList();

            ( _settings.ActiveProfileSlot switch
            {
                2 => ProfileBtn2,
                3 => ProfileBtn3,
                4 => ProfileBtn4,
                _ => ProfileBtn1
            }).IsChecked = true;
        }
        finally { _profileUiUpdating = false; }

        LoadActiveProfileIntoUi();
        InitializePresetsAndGameRules();
    }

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

    private void LoadActiveProfileIntoUi()
    {
        var prof = ActiveProfile;
        _profileUiUpdating = true;
        try
        {
            if (ProfileNameBox != null) ProfileNameBox.Text = prof.Name;
            SelectMButtonInUi(_selectedMButton);
        }
        finally { _profileUiUpdating = false; }
        UpdateControllerVisual();
    }

    private void SelectMButtonInUi(MButtonId id)
    {
        _selectedMButton = id;
        bool prev = _profileUiUpdating;
        _profileUiUpdating = true;
        try
        {
            (id switch
            {
                MButtonId.M1 => SelM1,
                MButtonId.M2 => SelM2,
                MButtonId.M3 => SelM3,
                MButtonId.M4 => SelM4,
                MButtonId.M5 => SelM5,
                _ => SelM6
            }).IsChecked = true;

            var target = ActiveProfile.Get(id);
            if (RemapTargetCombo != null) RemapTargetCombo.SelectedValue = target;
            if (SelectedMButtonTitle != null)
                SelectedMButtonTitle.Text = $"Seçili: {WolverineRemapAndProfiles.MButtonLabel(id)} → {WolverineRemapAndProfiles.TargetShortLabel(target)}";
        }
        finally { _profileUiUpdating = prev; }
        UpdateControllerVisual();
    }

    private void ProfileSlot_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _profileUiUpdating || sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int slot)) return;
        _settings.ActiveProfileSlot = Math.Clamp(slot, 1, 4);
        try { _store.Save(_settings); } catch { }
        LoadActiveProfileIntoUi();

        int s = _settings.ActiveProfileSlot;
        string name = ActiveProfile.Name;
        Task.Run(() =>
        {
            var (ok, msg) = WolverineRemapAndProfiles.ApplyProfileSwitch(s);
            Dispatcher.BeginInvoke(() =>
            {
                if (RemapStatusText != null)
                {
                    RemapStatusText.Text = ok ? $"✓ {name} seçildi ({msg})" : $"⚠ {msg}";
                    RemapStatusText.Foreground = ok ? GoodBrush : WarnBrush;
                }
            });
        });
    }

    private void ProfileName_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _profileUiUpdating || ProfileNameBox == null) return;
        string text = ProfileNameBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) text = $"Profil {_settings.ActiveProfileSlot}";
        ActiveProfile.Name = text;
        ProfileNameBox.Text = text;
        try { _store.Save(_settings); } catch { }
    }

    private void ProfileApplyAll_Click(object sender, RoutedEventArgs e)
    {
        ProfileName_LostFocus(sender, e);
        var prof = ActiveProfile;
        if (RemapStatusText != null)
        {
            RemapStatusText.Text = $"{prof.Name} kola yazılıyor…";
            RemapStatusText.Foreground = MutedBrush;
        }
        Task.Run(() =>
        {
            var (ok, msg) = WolverineRemapAndProfiles.ApplyFullProfile(prof);
            Dispatcher.BeginInvoke(() =>
            {
                if (RemapStatusText != null)
                {
                    RemapStatusText.Text = (ok ? "✓ " : "⚠ ") + msg;
                    RemapStatusText.Foreground = ok ? GoodBrush : WarnBrush;
                }
            });
        });
    }

    private void ProfileReset_Click(object sender, RoutedEventArgs e)
    {
        int slot = Math.Clamp(_settings.ActiveProfileSlot, 1, 4);
        var defaults = WolverineRemapAndProfiles.CreateDefaultProfiles();
        _settings.ControllerProfiles![slot - 1] = defaults[slot - 1];
        try { _store.Save(_settings); } catch { }
        LoadActiveProfileIntoUi();
        ProfileApplyAll_Click(sender, e);
    }

    private void MButtonSelect_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _profileUiUpdating || sender is not RadioButton { Tag: string tag } || !Enum.TryParse(tag, out MButtonId id)) return;
        SelectMButtonInUi(id);
    }

    private void VisualMButton_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse(tag, out MButtonId id)) return;
        SelectMButtonInUi(id);
    }

    private void VisualFrontButton_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse(tag, out RemapTarget target)) return;
        AssignTargetToSelectedMButton(target, sendToHardware: true);
    }

    private void RemapTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _profileUiUpdating || RemapTargetCombo?.SelectedValue is not RemapTarget target) return;
        AssignTargetToSelectedMButton(target, sendToHardware: true);
    }

    private void RemapAssignBtn_Click(object sender, RoutedEventArgs e)
    {
        if (RemapTargetCombo?.SelectedValue is not RemapTarget target) return;
        AssignTargetToSelectedMButton(target, sendToHardware: true);
    }

    private void AssignTargetToSelectedMButton(RemapTarget target, bool sendToHardware)
    {
        var prof = ActiveProfile;
        prof.Set(_selectedMButton, target);
        try { _store.Save(_settings); } catch { }

        _profileUiUpdating = true;
        try
        {
            if (RemapTargetCombo != null) RemapTargetCombo.SelectedValue = target;
            if (SelectedMButtonTitle != null)
                SelectedMButtonTitle.Text = $"Seçili: {WolverineRemapAndProfiles.MButtonLabel(_selectedMButton)} → {WolverineRemapAndProfiles.TargetShortLabel(target)}";
        }
        finally { _profileUiUpdating = false; }

        UpdateControllerVisual();
        if (!sendToHardware) return;

        int slot = prof.Slot;
        var mBtn = _selectedMButton;
        Task.Run(() =>
        {
            var (ok, msg) = WolverineRemapAndProfiles.ApplyButtonRemap(slot, mBtn, target);
            Dispatcher.BeginInvoke(() =>
            {
                if (RemapStatusText != null)
                {
                    RemapStatusText.Text = (ok ? "✓ " : "⚠ ") + msg;
                    RemapStatusText.Foreground = ok ? GoodBrush : WarnBrush;
                }
            });
        });
    }

    // ───────────────────────── Hazır düzenler (RemapPresets) ve oyuna göre otomatik profil ─────────────────────────

    private void InitializePresetsAndGameRules()
    {
        RemapPresetList.ItemsSource = RemapPresets.All;
        _settings.GameProfileRules ??= new List<GameProfileRule>();
        AutoGameProfilesCheck.IsChecked = _settings.AutoGameProfiles;
        RefreshGameRules();
    }

    private void RemapPresetApply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || RemapPresets.Find(id) is not { } preset) return;
        preset.ApplyTo(ActiveProfile, rename: true);
        try { _store.Save(_settings); } catch { }
        LoadActiveProfileIntoUi();
        ProfileApplyAll_Click(sender, e);   // write it to the pad's slot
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
                    try { (slot switch { 2 => ProfileBtn2, 3 => ProfileBtn3, 4 => ProfileBtn4, _ => ProfileBtn1 }).IsChecked = true; }
                    finally { _profileUiUpdating = false; }
                    LoadActiveProfileIntoUi();
                }
                GameRuleStatus.Text = ok ? $"✓ {rule.Game} öne geldi: kol P{slot} profiline geçti." : $"⚠ {rule.Game}: profil değiştirilemedi ({msg}).";
                GameRuleStatus.Foreground = ok ? GoodBrush : WarnBrush;
            });
        });
    }

    private void GameRuleAdd_Click(object sender, RoutedEventArgs e)
    {
        string? proc = _lastOtherForeground;
        if (string.IsNullOrEmpty(proc))
        {
            GameRuleStatus.Text = "Henüz öne gelen bir oyun görmedim: oyunu açıp bir kez öne getir, sonra buraya dönüp yine bas.";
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
        string note = $"✓ {game} → P{slot} ({ActiveProfile.Name}).";
        if (suggestion is { } sug)
        {
            note += $" Bu oyun için önerilen düzen: {sug.Preset.Genre} · {sug.Preset.Name} (listeden \"Uygula\" ile bu profile yükleyebilirsin).";
        }
        GameRuleStatus.Text = note;
        GameRuleStatus.Foreground = GoodBrush;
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

    private void KeysTab_Checked(object sender, RoutedEventArgs e)
    {
        if (KeysPanelBack == null || KeysPanelMine == null || KeysPanelPad == null) return;
        KeysPanelBack.Visibility = KeysTabBack.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        KeysPanelMine.Visibility = KeysTabMine.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        KeysPanelPad.Visibility = KeysTabPad.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── one-click shortcuts (ShortcutManager.Templates) and the pad's own shortcuts ──
    private sealed record TemplateRow(string Key, string Label, string ComboText, string ButtonText, bool CanAdd);
    private sealed record BuiltInRow(string Category, string Combo, string Description, string? RelatedKey, Visibility RelatedVisibility);

    private void RefreshShortcutTemplates()
    {
        if (ShortcutTemplateList == null) return;
        var list = _settings.Shortcuts ?? new List<UserShortcut>();
        ShortcutTemplateList.ItemsSource = ShortcutManager.Templates.Select(t =>
        {
            bool has = list.Any(s => s.Kind == ShortcutTriggerKind.ControllerCombo && s.Action == t.Action);
            bool comboTaken = !has && list.Any(s => s.Kind == ShortcutTriggerKind.ControllerCombo && s.ControllerButtons == t.Buttons);
            return new TemplateRow(t.Key, ShortcutManager.ActionLabel(t.Action), ShortcutManager.FormatControllerCombo(t.Buttons, ControllerShortcutTracker.MinHoldMs),
                has ? "✓ Ekli" : comboTaken ? "Tuş dolu" : "＋ Ekle", !has && !comboTaken);
        }).ToList();
        BuiltInShortcutsList.ItemsSource = ShortcutManager.BuiltInShortcuts.Select(b =>
            new BuiltInRow(b.Category, b.Combo, b.Description, b.RelatedTemplate, b.RelatedTemplate == null ? Visibility.Collapsed : Visibility.Visible)).ToList();
    }

    private void ShortcutTemplateAdd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key } || ShortcutManager.FindTemplate(key) is not { } t) return;
        _settings.Shortcuts ??= new List<UserShortcut>();
        if (_settings.Shortcuts.Any(s => s.Kind == ShortcutTriggerKind.ControllerCombo && s.Action == t.Action))
        {
            ShortcutStatusText.Text = "Bu görev için zaten bir kol kısayolun var.";
            ShortcutStatusText.Foreground = WarnBrush;
        }
        else
        {
            var other = _settings.Shortcuts.FirstOrDefault(s => s.Kind == ShortcutTriggerKind.ControllerCombo && s.ControllerButtons == t.Buttons);
            if (other != null)
            {
                ShortcutStatusText.Text = $"{ShortcutManager.FormatControllerCombo(t.Buttons)} zaten \"{other.ActionDisplay}\" için kullanılıyor.";
                ShortcutStatusText.Foreground = WarnBrush;
            }
            else
            {
                var sc = ShortcutManager.FromTemplate(t);
                _settings.Shortcuts.Add(sc);
                try { _store.Save(_settings); } catch { }
                ShortcutStatusText.Text = $"✓ Eklendi: {sc.TriggerDisplay} → {sc.ActionDisplay}";
                ShortcutStatusText.Foreground = GoodBrush;
            }
        }
        if (KeysTabPad.IsChecked == true) { KeysTabMine.IsChecked = true; }   // show it in the list
        RefreshUserShortcutsList();
    }

    private static readonly SolidColorBrush VisNormalBg = new(Color.FromRgb(0x16, 0x26, 0x42));
    private static readonly SolidColorBrush VisNormalBorder = new(Color.FromRgb(0x3B, 0x55, 0x8A));
    private static readonly SolidColorBrush VisSelectedBg = new(Color.FromRgb(0x12, 0x3D, 0x28));
    private static readonly SolidColorBrush VisSelectedBorder = new(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush VisLiveBg = new(Color.FromRgb(0x0E, 0x4A, 0x6B));
    private static readonly SolidColorBrush VisLiveBorder = new(Color.FromRgb(0x38, 0xBD, 0xF8));

    private void UpdateControllerVisual(ushort liveButtons = 0)
    {
        if (VisM1 == null) return;
        var prof = ActiveProfile;
        var selectedTarget = prof.Get(_selectedMButton);

        void StyleM(Border b, TextBlock val, MButtonId id)
        {
            bool sel = id == _selectedMButton;
            var t = prof.Get(id);
            val.Text = WolverineRemapAndProfiles.TargetShortLabel(t);
            val.Foreground = sel ? GoodBrush : System.Windows.Media.Brushes.White;
            b.Background = sel ? VisSelectedBg : VisNormalBg;
            b.BorderBrush = sel ? VisSelectedBorder : VisNormalBorder;
            b.BorderThickness = new Thickness(sel ? 2.2 : 1.3);
        }

        StyleM(VisM1, VisM1Val, MButtonId.M1);
        StyleM(VisM2, VisM2Val, MButtonId.M2);
        StyleM(VisM3, VisM3Val, MButtonId.M3);
        StyleM(VisM4, VisM4Val, MButtonId.M4);
        StyleM(VisM5, VisM5Val, MButtonId.M5);
        StyleM(VisM6, VisM6Val, MButtonId.M6);

        void StyleFront(Border? b, RemapTarget target, ushort xinputMask)
        {
            if (b == null) return;
            bool isLive = xinputMask != 0 && (liveButtons & xinputMask) != 0;
            bool isMappedTarget = selectedTarget == target;
            if (isLive)
            {
                b.Background = VisLiveBg;
                b.BorderBrush = VisLiveBorder;
                b.BorderThickness = new Thickness(2.2);
            }
            else if (isMappedTarget)
            {
                b.Background = VisSelectedBg;
                b.BorderBrush = VisSelectedBorder;
                b.BorderThickness = new Thickness(2.2);
            }
            else
            {
                b.Background = VisNormalBg;
                b.BorderBrush = VisNormalBorder;
                b.BorderThickness = new Thickness(1.2);
            }
        }

        StyleFront(VisA, RemapTarget.A, XInputHaptics.ButtonA);
        StyleFront(VisB, RemapTarget.B, XInputHaptics.ButtonB);
        StyleFront(VisX, RemapTarget.X, XInputHaptics.ButtonX);
        StyleFront(VisY, RemapTarget.Y, XInputHaptics.ButtonY);
        StyleFront(VisLB, RemapTarget.LB, XInputHaptics.ButtonLeftShoulder);
        StyleFront(VisRB, RemapTarget.RB, XInputHaptics.ButtonRightShoulder);
        StyleFront(VisLT, RemapTarget.LT, 0);
        StyleFront(VisRT, RemapTarget.RT, 0);
        StyleFront(VisL3, RemapTarget.L3, ShortcutManager.ButtonLeftThumb);
        StyleFront(VisR3, RemapTarget.R3, ShortcutManager.ButtonRightThumb);
        StyleFront(VisDpadUp, RemapTarget.DpadUp, XInputHaptics.ButtonDpadUp);
        StyleFront(VisDpadDown, RemapTarget.DpadDown, XInputHaptics.ButtonDpadDown);
        StyleFront(VisDpadLeft, RemapTarget.DpadLeft, XInputHaptics.ButtonDpadLeft);
        StyleFront(VisDpadRight, RemapTarget.DpadRight, XInputHaptics.ButtonDpadRight);
        StyleFront(VisView, RemapTarget.View, XInputHaptics.ButtonView);
        StyleFront(VisMenu, RemapTarget.Menu, XInputHaptics.ButtonMenu);
    }

    private void UpdateControllerVisualLiveButtons(ushort pressedButtons)
    {
        if (ShortcutsPage == null || ShortcutsPage.Visibility != Visibility.Visible) return;
        if (pressedButtons == _lastVisualPressedButtons) return;
        _lastVisualPressedButtons = pressedButtons;
        UpdateControllerVisual(pressedButtons);
        if (ControllerLiveActionText != null)
        {
            ControllerLiveActionText.Text = pressedButtons == 0
                ? "Canlı: Hazır"
                : "Canlı basılı: " + ShortcutManager.FormatControllerCombo(pressedButtons, 0);
        }
    }

    private void RefreshUserShortcutsList()
    {
        if (UserShortcutsList == null) return;
        UserShortcutsList.ItemsSource = null;
        UserShortcutsList.ItemsSource = _settings.Shortcuts;
        RefreshShortcutTemplates();
    }

    private void UpdateShortcutDraftDisplay()
    {
        if (ShortcutCapturedText == null) return;
        bool pad = ShortcutKindPad.IsChecked == true;
        if (ShortcutHoldRow != null)
            ShortcutHoldRow.Visibility = pad ? Visibility.Visible : Visibility.Collapsed;
        ShortcutCapturedText.Text = pad
            ? ShortcutManager.FormatControllerCombo(_draftPadButtons, _draftHoldMs)
            : ShortcutManager.FormatKeyboardHotkey(_draftKeyModifiers, _draftVirtualKey);
    }

    private void ShortcutsBackground_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings.BackgroundShortcutsEnabled = ShortcutsBackgroundCheck.IsChecked == true;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol ayarı", ex); }
        RegisterWindowHotkeys();
    }

    private void ShortcutsRestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        _settings.Shortcuts = ShortcutManager.CreateDefaultShortcuts();
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol sıfırlama", ex); }
        RefreshUserShortcutsList();
        RegisterWindowHotkeys();
        ShortcutStatusText.Text = "✓ Varsayılan özel kısayollar yüklendi.";
        ShortcutStatusText.Foreground = GoodBrush;
    }

    private void ShortcutKind_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        StopShortcutCapture();
        UpdateShortcutDraftDisplay();
    }

    private void ShortcutHold_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int ms)) return;
        _draftHoldMs = ms;
        UpdateShortcutDraftDisplay();
    }

    private void ShortcutCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingPadShortcut || _capturingKeyShortcut)
        {
            StopShortcutCapture();
            return;
        }

        if (ShortcutKindPad.IsChecked == true)
        {
            _capturingPadShortcut = true;
            _capturedPadPeakMask = 0;
            ShortcutCaptureBtn.Content = "■ İptal";
            ShortcutCapturedText.Text = "Kumandadan tuşlara bas (örn. ⧉ View + Yön)…";
            ShortcutStatusText.Text = "Kumanda dinleniyor: istediğin tuşlara aynı anda basıp bırak.";
            ShortcutStatusText.Foreground = WarnBrush;
        }
        else
        {
            _capturingKeyShortcut = true;
            ShortcutCaptureBtn.Content = "■ İptal";
            ShortcutCapturedText.Text = "Klavyeden kombinasyona bas (örn. Ctrl + Alt + M)…";
            ShortcutStatusText.Text = "Klavye dinleniyor: tuş kombinasyonuna bas.";
            ShortcutStatusText.Foreground = WarnBrush;
            PreviewKeyDown -= Window_ShortcutCapturePreviewKeyDown;
            PreviewKeyDown += Window_ShortcutCapturePreviewKeyDown;
            Focus();
        }
    }

    private void StopShortcutCapture()
    {
        _capturingPadShortcut = false;
        _capturingKeyShortcut = false;
        PreviewKeyDown -= Window_ShortcutCapturePreviewKeyDown;
        if (ShortcutCaptureBtn != null) ShortcutCaptureBtn.Content = "🎯 Tuşları Dinle";
        UpdateShortcutDraftDisplay();
    }

    private void HandleShortcutPadCaptureTick(ushort currentButtons)
    {
        if (currentButtons != 0)
        {
            _capturedPadPeakMask |= currentButtons;
            ShortcutCapturedText.Text = "Basılıyor: " + ShortcutManager.FormatControllerCombo(_capturedPadPeakMask, _draftHoldMs);
            return;
        }

        // Buttons released after at least one button was pressed: finalize capture.
        if (_capturedPadPeakMask != 0)
        {
            _draftPadButtons = _capturedPadPeakMask;
            // a single button is pressed all the time in games: hold it 2 s (combos need at least 1 s anyway)
            if (ShortcutManager.CountBits(_draftPadButtons) == 1 && _draftHoldMs < 2000)
            {
                ShortcutHold800.IsChecked = true;
                _draftHoldMs = 2000;
            }
            StopShortcutCapture();
            ShortcutStatusText.Text = "✓ Kumanda kombinasyonu yakalandı: " + ShortcutManager.FormatControllerCombo(_draftPadButtons, _draftHoldMs);
            ShortcutStatusText.Foreground = GoodBrush;
        }
    }

    private void Window_ShortcutCapturePreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!_capturingKeyShortcut) return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            StopShortcutCapture();
            ShortcutStatusText.Text = "Tuş yakalama iptal edildi.";
            ShortcutStatusText.Foreground = MutedBrush;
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

        _draftKeyModifiers = mods;
        _draftVirtualKey = vk;
        StopShortcutCapture();
        ShortcutStatusText.Text = "✓ Klavye kısayolu yakalandı: " + ShortcutManager.FormatKeyboardHotkey(_draftKeyModifiers, _draftVirtualKey);
        ShortcutStatusText.Foreground = GoodBrush;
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
        if (!ok)
        {
            ShortcutStatusText.Text = "⚠ " + err;
            ShortcutStatusText.Foreground = WarnBrush;
            return;
        }

        _settings.Shortcuts ??= new List<UserShortcut>();
        // Replace existing shortcut with identical trigger so duplicates don't pile up.
        _settings.Shortcuts.RemoveAll(existing =>
            existing.Kind == sc.Kind &&
            (sc.Kind == ShortcutTriggerKind.ControllerCombo
                ? existing.ControllerButtons == sc.ControllerButtons
                : existing.KeyModifiers == sc.KeyModifiers && existing.VirtualKey == sc.VirtualKey));

        _settings.Shortcuts.Add(sc);
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol kaydı", ex); }
        RefreshUserShortcutsList();
        RegisterWindowHotkeys();
        ShortcutStatusText.Text = $"✓ Kısayol eklendi: {sc.TriggerDisplay} → {sc.ActionDisplay}";
        ShortcutStatusText.Foreground = GoodBrush;
    }

    private void UserShortcutEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not System.Windows.Controls.CheckBox { Tag: string id } cb || _settings.Shortcuts == null) return;
        var sc = _settings.Shortcuts.FirstOrDefault(s => s.Id == id);
        if (sc == null) return;
        sc.Enabled = cb.IsChecked == true;
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol güncelleme", ex); }
        RegisterWindowHotkeys();
    }

    private void UserShortcutTest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || _settings.Shortcuts == null) return;
        var sc = _settings.Shortcuts.FirstOrDefault(s => s.Id == id);
        if (sc == null) return;
        ExecuteShortcutAction(sc.Action, sc.TriggerDisplay);
    }

    private void UserShortcutDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || _settings.Shortcuts == null) return;
        _settings.Shortcuts.RemoveAll(s => s.Id == id);
        try { _store.Save(_settings); } catch (Exception ex) { NoteError("Kısayol silme", ex); }
        RefreshUserShortcutsList();
        RegisterWindowHotkeys();
        ShortcutStatusText.Text = "Kısayol silindi.";
        ShortcutStatusText.Foreground = MutedBrush;
    }

    private bool EvaluateCustomControllerShortcuts(ushort currentButtons)
    {
        UpdateControllerVisualLiveButtons(currentButtons);
        if (_settings.Shortcuts == null || _settings.Shortcuts.Count == 0) return false;
        if (!_settings.BackgroundShortcutsEnabled)
        {
            IntPtr fg = GetForegroundWindow();
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid != (uint)Environment.ProcessId) return false;
        }

        var fired = _shortcutTracker.Evaluate(_settings.Shortcuts, currentButtons, Environment.TickCount64);
        if (fired.Count == 0) return false;
        foreach (var sc in fired)
        {
            ExecuteShortcutAction(sc.Action, sc.TriggerDisplay);
        }
        return true;
    }

    private void RegisterWindowHotkeys()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (_hwndSource == null)
        {
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProcHotkey);
        }

        foreach (int id in _registeredHotkeyIds)
            UnregisterHotKey(hwnd, id);
        _registeredHotkeyIds.Clear();

        if (_settings.Shortcuts == null) return;
        int index = 0;
        foreach (var sc in _settings.Shortcuts)
        {
            if (!sc.Enabled || sc.Kind != ShortcutTriggerKind.KeyboardHotkey || sc.VirtualKey <= 0)
            {
                index++;
                continue;
            }
            int hotkeyId = HotkeyBaseId + index;
            if (RegisterHotKey(hwnd, hotkeyId, (uint)sc.KeyModifiers, (uint)sc.VirtualKey))
                _registeredHotkeyIds.Add(hotkeyId);
            index++;
        }
    }

    private IntPtr WndProcHotkey(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && !_capturingKeyShortcut && _settings.Shortcuts != null)
        {
            if (!_settings.BackgroundShortcutsEnabled)
            {
                IntPtr fg = GetForegroundWindow();
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid != (uint)Environment.ProcessId) return IntPtr.Zero;
            }
            int idx = wParam.ToInt32() - HotkeyBaseId;
            if (idx >= 0 && idx < _settings.Shortcuts.Count)
            {
                var sc = _settings.Shortcuts[idx];
                if (sc.Enabled && sc.Kind == ShortcutTriggerKind.KeyboardHotkey)
                {
                    handled = true;
                    ExecuteShortcutAction(sc.Action, sc.TriggerDisplay);
                }
            }
        }
        return IntPtr.Zero;
    }

    private void ExecuteShortcutAction(ShortcutAction action, string triggerLabel)
    {
        switch (action)
        {
            case ShortcutAction.CycleOutput:
                CycleMode();
                break;
            case ShortcutAction.OutputPhysical:
                SetOutput(GameOutput.Physical, OutputMatrix.OnSelect(GameOutput.Physical, _features));
                break;
            case ShortcutAction.OutputXbox360:
                SetOutput(GameOutput.Xbox360, OutputMatrix.OnSelect(GameOutput.Xbox360, _features));
                break;
            case ShortcutAction.OutputXboxSeries:
                SetOutput(GameOutput.XboxSeries, OutputMatrix.OnSelect(GameOutput.XboxSeries, _features));
                break;
            case ShortcutAction.OutputDualShock4:
                SetOutput(GameOutput.DualShock4, OutputMatrix.OnSelect(GameOutput.DualShock4, _features));
                break;
            case ShortcutAction.OutputDualSense:
                SetOutput(GameOutput.DualSense, OutputMatrix.OnSelect(GameOutput.DualSense, _features));
                break;
            case ShortcutAction.TogglePalmAudio:
                ClickFeature(OutputFeature.PalmAudio, null);
                break;
            case ShortcutAction.ToggleMelody:
                AudioMelody.IsChecked = AudioMelody.IsChecked != true;
                break;
            case ShortcutAction.CycleOutputLevel:
                int nextLevel = _settings.OutputLevelPercent switch { < 50 => 50, < 75 => 75, < 100 => 100, _ => 25 };
                SelectLevelPreset(nextLevel);
                break;
            case ShortcutAction.VibrationLevelUp:
                int upLevel = Math.Min(100, _settings.OutputLevelPercent + 25);
                SelectLevelPreset(upLevel);
                break;
            case ShortcutAction.VibrationLevelDown:
                int downLevel = Math.Max(25, _settings.OutputLevelPercent - 25);
                SelectLevelPreset(downLevel);
                break;
            case ShortcutAction.RgbBrightnessUp:
                RgbBrightnessSlider.Value = Math.Min(100, _settings.RgbBrightnessPercent + 25);
                break;
            case ShortcutAction.RgbBrightnessDown:
                RgbBrightnessSlider.Value = Math.Max(0, _settings.RgbBrightnessPercent - 25);
                break;
            case ShortcutAction.ToggleRgbPower:
                ToggleRgbPower();
                break;
            case ShortcutAction.CycleRgbEffect:
                CycleRgbEffect();
                break;
            case ShortcutAction.SwitchToXboxMode:
                if (PadModeXboxBtn.IsEnabled) PadModeXbox_Click(this, new RoutedEventArgs());
                break;
            case ShortcutAction.ToggleWindowVisibility:
                if (IsVisible && WindowState != WindowState.Minimized) Hide();
                else RestoreWindow();
                break;
        }
        string msg = $"✓ Kısayol çalıştı ({triggerLabel}): {ShortcutManager.ActionLabel(action)}";
        if (ShortcutStatusText != null)
        {
            ShortcutStatusText.Text = msg;
            ShortcutStatusText.Foreground = GoodBrush;
        }
        DiagnosticsService.Info($"Shortcut executed ({triggerLabel}) -> {action}");
    }
}
