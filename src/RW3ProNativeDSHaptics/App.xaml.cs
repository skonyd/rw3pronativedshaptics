using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace RW3ProNativeDSHaptics;

public partial class App : System.Windows.Application
{
    internal const string StartVirtualDualSenseArg = ElevatedLaunchTask.BridgeArg;
    internal const string StartXboxAudioBridgeArg = "--start-xbox-audio-bridge";

    private Mutex? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Login bridge (SYSTEM, boot task): no window, no tray, no single-instance mutex; runs until stopped.
        if (e.Args.FirstOrDefault() == LoginBridge.Arg)
        {
            base.OnStartup(e);
            Shutdown(await Task.Run(LoginBridge.Run));
            return;
        }
        // A separate synthetic source process never owns HAR or a mode window.
        // It must run alongside the receiver's single-instance mutex.
        // Elevated HIDMaestro setup step (install / self-test / uninstall): no window, no mutex.
        if (VirtualControllerSetup.IsElevatedCommand(e.Args.FirstOrDefault()))
        {
            base.OnStartup(e);
            Shutdown(VirtualControllerSetup.RunElevatedCommand(e.Args[0]));
            return;
        }
        if (e.Args.FirstOrDefault() == "--emit-channel-fixture")
        {
            base.OnStartup(e);
            Shutdown(await EndpointFixturePlayer.RunCommandAsync(e.Args));
            return;
        }
        // Started from a packaged app (Claude/Codex desktop): its file/registry redirection would give this
        // run its own settings, log and HidHide restore file. Restart as a plain desktop app, before the mutex.
        if (!e.Args.Contains(PackageContext.NoBreakawayArg, StringComparer.OrdinalIgnoreCase) &&
            PackageContext.RelaunchOutsideForeignPackage(e.Args, DiagnosticsService.Info))
        {
            base.OnStartup(e);
            Shutdown();
            return;
        }
        const string mutexName = "Local\\RW3ProNativeDSHaptics-86c4b6ce-01e6-4f34-95aa-e9f43bd073fd";
        _singleInstance = new Mutex(true, mutexName, out bool created);
        // The elevated instance waits while the original releases its motor outputs and mutex.
        if (!created && (e.Args.Contains(StartVirtualDualSenseArg, StringComparer.OrdinalIgnoreCase) ||
                         e.Args.Contains(StartXboxAudioBridgeArg, StringComparer.OrdinalIgnoreCase)))
        {
            try { created = _singleInstance.WaitOne(TimeSpan.FromSeconds(8)); }
            catch (AbandonedMutexException) { created = true; }
        }
        if (!created)
        {
            System.Windows.MessageBox.Show("RW3 Pro Haptics zaten çalışıyor. Sistem tepsisindeki simgesini açın.", "RW3 Pro Haptics",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
        // Elevated RW3: bring the login bridge's Program Files copy up to this build (no-op when it is not installed).
        if (Environment.IsPrivilegedProcess) _ = Task.Run(LoginBridgeTask.RefreshIfStale);
        GipVirtualPadProbe.RunIfRequested();   // one-shot research probe, only when its flag file exists
        // The GIP proxy needs the pad's WinUSB pipe, which only an elevated RW3 opens; with the 'Kolun kendisi' output RW3
        // does not elevate by itself (2026-11-23 20:45: the proxy never started). Hand over to the elevated task.
        // Direct mode (the pad on WinUSB) likewise: only the elevated RW3 opens the pad, so a non-elevated one cannot light
        // it, remap it, read its buttons or feed a game from it, in any output. Until 2026-12-05 only the Xbox-bridge
        // start handed over; with a USB DualSense in Native mode RW3 stayed non-elevated for days (E-20261205-98).
        bool proxy = File.Exists(GipProxy.FlagFile),
            direct = !proxy && !e.Args.Contains("--self-test", StringComparer.OrdinalIgnoreCase) && WinUsbGipTransport.DevicePresent();
        if (!Environment.IsPrivilegedProcess && (proxy || direct) && !e.Args.Contains(StartVirtualDualSenseArg, StringComparer.OrdinalIgnoreCase)
            && ElevatedLaunchTask.TryRun())
        {
            DiagnosticsService.Info(proxy ? "GIP proxy: flag set, restarting RW3 elevated through the task."
                : "Direct mode: the pad is on WinUSB, restarting RW3 elevated through the task.");
            Shutdown();
            return;
        }
        GipProxy.RunIfRequested();   // experimental GIP proxy, only while its flag file exists
        // CI / packaged-app smoke check: no device, window or vendor DLL needed.
        if (e.Args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            bool valid = NativeStereoFixture.ValidateSeparation(HapticTestChannel.Left) &&
                NativeStereoFixture.ValidateSeparation(HapticTestChannel.Right) &&
                NativePcmTestPlayer.VerifyIsolatedChannel(HapticTestChannel.Left) &&
                NativePcmTestPlayer.VerifyIsolatedChannel(HapticTestChannel.Right);
            Shutdown(valid ? 0 : 1);
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticsService.Error("Unhandled UI exception", args.Exception);
            try
            {
                if (MainWindow is MainWindow main) main.RecoverFromUnexpectedError(args.Exception);
                System.Windows.MessageBox.Show(
                    "Beklenmeyen hata kaydedildi. Güvenlik için titreşim işlemi durduruldu.\n" + args.Exception.Message,
                    "RW3 Pro · Hata", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            }
            catch
            {
                args.Handled = false;
            }
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagnosticsService.Error("Unobserved background task", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                DiagnosticsService.Error("Fatal unhandled exception", ex);
        };
        var window = new MainWindow();
        MainWindow = window;
        if (!e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
            window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstance?.ReleaseMutex(); } catch (ApplicationException) { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
