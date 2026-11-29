using System;
using System.Threading;
using Windows.Gaming.Input;
using Windows.Gaming.Input.Custom;

namespace RW3ProNativeDSHaptics;

/// <summary>
/// Shared state for Sensa in Xbox mode: the setting, whether the engine is driving the controller over GIP, and the
/// trigger-motor strengths the virtual DualSense bridge publishes for the engine's next frame.
/// </summary>
public static class XboxSensa
{
    /// <summary>Settings page: in Xbox mode, drive palms and trigger motors through Sensa. Default on.</summary>
    public static volatile bool Enabled = true;
    /// <summary>"RW3'ün tetik titreşimi" (virtual Xbox 360 / PS4 pads): the engine adds short trigger-motor pulses on the
    /// side of each sound hit; the virtual pad bridge adds the hits of the game's rumble.</summary>
    public static volatile bool SynthTriggers;
    /// <summary>The engine has an open GIP route and sends Xbox-mode Sensa frames.</summary>
    public static volatile bool Active;
    private static long _triggers, _triggerTick;
    private static long _rumble, _rumbleTick;
    private static int _maxSentL, _maxSentR;

    /// <summary>Engine: raw trigger strengths (0..63) of a frame it sent; the periodic log reads and resets the maxima.</summary>
    public static void NoteSent(int left, int right)
    {
        if (left > Volatile.Read(ref _maxSentL)) Volatile.Write(ref _maxSentL, left);
        if (right > Volatile.Read(ref _maxSentR)) Volatile.Write(ref _maxSentR, right);
    }
    private static long _palmFrames;
    /// <summary>Engine: a sent frame carried palm bands (not only triggers). The periodic log reads and resets it.</summary>
    public static void NotePalm() => Interlocked.Increment(ref _palmFrames);
    public static long TakePalmFrames() => Interlocked.Exchange(ref _palmFrames, 0);
    public static (int Left, int Right) TakeMaxSent() => (Interlocked.Exchange(ref _maxSentL, 0), Interlocked.Exchange(ref _maxSentR, 0));

    /// <summary>Bridge → engine: trigger-motor strengths 0..1 (after mix and output level).</summary>
    public static void SetTriggers(double left, double right)
    {
        static int Q(double v) => (int)Math.Round((double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0) * 65535);
        Interlocked.Exchange(ref _triggers, ((long)Q(left) << 16) | (uint)Q(right));
        Interlocked.Exchange(ref _triggerTick, Environment.TickCount64);
    }

    /// <summary>The latest trigger strengths, or zero when the bridge has not published for <paramref name="maxAgeMs"/>.</summary>
    public static (double Left, double Right) Triggers(long maxAgeMs = 100)
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _triggerTick) > maxAgeMs) return (0, 0);
        long v = Interlocked.Read(ref _triggers);
        return (((v >> 16) & 0xFFFF) / 65535.0, (v & 0xFFFF) / 65535.0);
    }

    /// <summary>Bridge → engine (direct mode): body-rumble strengths 0..1, played in the palms.</summary>
    public static void SetRumble(double left, double right)
    {
        static int Q(double v) => (int)Math.Round((double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0) * 65535);
        Interlocked.Exchange(ref _rumble, ((long)Q(left) << 16) | (uint)Q(right));
        Interlocked.Exchange(ref _rumbleTick, Environment.TickCount64);
    }

    /// <summary>The latest body-rumble strengths, or zero when the bridge has not published for <paramref name="maxAgeMs"/>.</summary>
    public static (double Left, double Right) Rumble(long maxAgeMs = 100)
    {
        if (Environment.TickCount64 - Interlocked.Read(ref _rumbleTick) > maxAgeMs) return (0, 0);
        long v = Interlocked.Read(ref _rumble);
        return (((v >> 16) & 0xFFFF) / 65535.0, (v & 0xFFFF) / 65535.0);
    }
}

/// <summary>
/// Sends Sensa frames to the Wolverine V3 Pro in Xbox mode through Windows.Gaming.Input.Custom.
/// <list type="bullet">
/// <item>Route: a custom factory for Razer's GIP interface <c>{AAE22FB7-E167-4908-9A40-FF9C687FA986}</c> receives a
/// <see cref="GipGameControllerProvider"/>.</item>
/// <item>Packet: the Razer command (class 0x16, cmd 0x0E, args <c>[01, frame]</c>) is wrapped in GIP message 0x0F, the way
/// Razer Controller Setup for Xbox wraps its packets: 60 bytes <c>[status, tx, 0, 0, 0, size, class, cmd, args…]</c>, XOR of
/// bytes 2..57 at byte 58.</item>
/// </list>
/// Fire-and-forget: Windows does not hand the 0x10 answers to the sink. See docs/research/XBOX_MODE_HAPTICS_ROUTE.md.
/// </summary>
public sealed class GipSensaTransport
{
    public static readonly Guid RazerInterface = new("AAE22FB7-E167-4908-9A40-FF9C687FA986");
    public static GipSensaTransport Shared { get; } = new();

    static GipSensaTransport()
    {
        WolverineLightingAndBattery.GipPacketSender = pkt =>
        {
            Shared.TryOpen();
            bool ok = Shared.SendRawPacket(pkt);
            return (ok, Shared.LastError);
        };
        WolverineLightingAndBattery.WgiBatteryReader = TryReadWgiBattery;
    }

    private static readonly GameInputRumble BatteryProbe = new(allowOutput: false);

    private static BatteryStatus? TryReadWgiBattery()
    {
        try
        {
            if (BatteryProbe.TryReadBattery() is { Available: true } giStatus)
                return giStatus;
        }
        catch { }

        try
        {
            foreach (var raw in RawGameController.RawGameControllers)
            {
                if (raw.HardwareVendorId != 0x1532) continue;
                var rep = raw.TryGetBatteryReport();
                if (rep == null) continue;
                int? full = rep.FullChargeCapacityInMilliwattHours;
                int? rem = rep.RemainingCapacityInMilliwattHours;
                var st = rep.Status;
                bool charging = st == Windows.System.Power.BatteryStatus.Charging;
                if (full is > 0 && rem is >= 0)
                {
                    int pct = Math.Clamp((int)Math.Round(rem.Value * 100.0 / full.Value), 0, 100);
                    string label = charging ? $"⚡ %{pct} (Şarj)" : $"🔋 %{pct}";
                    return new BatteryStatus(true, pct, charging, "Windows.Gaming.Input", label);
                }
                if (charging)
                    return new BatteryStatus(true, 100, true, "Windows.Gaming.Input", "⚡ Şarj oluyor");
            }
        }
        catch { }
        return null;
    }

    private GipGameControllerProvider? _provider;
    private int _registered;
    private byte _tx;
    private readonly object _sendGate = new();
    private readonly byte[] _packet = new byte[SensaXboxFrameEncoder.GipPacketLength];
    public long FramesSent { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Open through WGI's custom GIP provider, or (direct mode, docs/WINUSB_DIRECT_MODE.md) on the pad's own WinUSB
    /// GIP pipe, where Windows' focus gate does not apply.</summary>
    public bool IsOpen => WinUsbGipTransport.Shared.IsOpen || Volatile.Read(ref _provider) is { IsConnected: true };

    /// <summary>Registers the factory once (process-wide); returns whether a connected controller is available now.
    /// Windows hands the provider over asynchronously, so a first call usually returns false.</summary>
    public bool TryOpen()
    {
        if (WinUsbGipTransport.DevicePresent() && WinUsbGipTransport.Shared.TryOpen()) return true;   // direct mode
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            try { GameControllerFactoryManager.RegisterCustomFactoryForGipInterface(new Factory(this), RazerInterface); }
            catch (Exception ex) { LastError = ex.Message; DiagnosticsService.Error("Xbox Sensa: GIP factory", ex); }
        }
        return IsOpen;
    }

    public bool Send(ReadOnlySpan<byte> frame)
    {
        if (WinUsbGipTransport.Shared.IsOpen)
        {
            // direct mode: the same 60-byte Razer packet, straight on the pad's GIP pipe
            Span<byte> packet = stackalloc byte[SensaXboxFrameEncoder.GipPacketLength];
            SensaXboxFrameEncoder.BuildGipPacket(frame, _tx++, packet);
            bool ok = WinUsbGipTransport.Shared.SendRazer(packet);
            if (ok) FramesSent++;
            return ok;
        }
        var p = Volatile.Read(ref _provider);
        if (p == null) return false;
        try
        {
            lock (_sendGate)
            {
                SensaXboxFrameEncoder.BuildGipPacket(frame, _tx++, _packet);
                p.SendMessage(GipMessageClass.Command, 0x0F, _packet);
                FramesSent++;
            }
            return true;
        }
        catch (Exception ex) { LastError = $"0x{ex.HResult:X8} {ex.Message}"; Volatile.Write(ref _provider, null); return false; }
    }

    /// <summary>Sends a complete 60-byte GIP 0x0F Razer command packet (e.g. Class 0x0F RGB lighting commands).</summary>
    public bool SendRawPacket(byte[] packet)
    {
        if (packet == null || packet.Length != SensaXboxFrameEncoder.GipPacketLength) return false;
        // direct mode: the pad's own GIP pipe. Until 2026-11-29 this went only to Windows' GIP provider, which does not
        // exist in direct mode, so RGB, M1-M6 and profile commands from the UI failed there.
        if (WinUsbGipTransport.Shared.IsOpen)
        {
            bool sent = WinUsbGipTransport.Shared.SendRazer(packet);
            if (!sent) LastError = "doğrudan mod borusu yazılamadı";
            return sent;
        }
        var p = Volatile.Read(ref _provider);
        if (p == null) return false;
        try
        {
            lock (_sendGate)
            {
                p.SendMessage(GipMessageClass.Command, 0x0F, packet);
            }
            return true;
        }
        catch (Exception ex) { LastError = $"0x{ex.HResult:X8} {ex.Message}"; Volatile.Write(ref _provider, null); return false; }
    }

    private sealed class Factory(GipSensaTransport owner) : ICustomGameControllerFactory
    {
        public object CreateGameController(IGameControllerProvider provider)
        {
            if (provider is GipGameControllerProvider gip && gip.HardwareVendorId == 0x1532)
            {
                Volatile.Write(ref owner._provider, gip);
                DiagnosticsService.Info($"Xbox Sensa: GIP route to 1532:{gip.HardwareProductId:X4} (fw {gip.FirmwareVersionInfo.Major}.{gip.FirmwareVersionInfo.Minor}.{gip.FirmwareVersionInfo.Build}).");
            }
            return new Sink();
        }
        public void OnGameControllerAdded(IGameController value) { }
        public void OnGameControllerRemoved(IGameController value)
        {
            var p = Volatile.Read(ref owner._provider);
            if (p != null && !p.IsConnected) Volatile.Write(ref owner._provider, null);
        }
    }

    private sealed class Sink : IGipGameControllerInputSink
    {
        public void OnInputResumed(ulong timestamp) { }
        public void OnInputSuspended(ulong timestamp) { }
        public void OnKeyReceived(ulong timestamp, byte keyCode, bool isPressed) { }
        public void OnMessageReceived(ulong timestamp, GipMessageClass messageClass, byte messageId, byte sequenceId, byte[] messageBuffer) { }
    }
}
