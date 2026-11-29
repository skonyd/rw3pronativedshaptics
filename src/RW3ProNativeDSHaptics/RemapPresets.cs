using System;
using System.Collections.Generic;
using System.Linq;

namespace RW3ProNativeDSHaptics;

/// <summary>A ready-made M1–M6 layout. Hints say what each button does in games of that kind (shown in the UI).</summary>
public sealed record RemapPreset(
    string Id, string Name, string Genre, string Description,
    RemapTarget M1, RemapTarget M2, RemapTarget M3, RemapTarget M4, RemapTarget M5, RemapTarget M6,
    string Hints)
{
    public RemapTarget Get(MButtonId id) => id switch
    {
        MButtonId.M1 => M1, MButtonId.M2 => M2, MButtonId.M3 => M3,
        MButtonId.M4 => M4, MButtonId.M5 => M5, MButtonId.M6 => M6,
        _ => RemapTarget.Disabled
    };

    /// <summary>Copies the layout into a profile (its slot and name stay unless <paramref name="rename"/>).</summary>
    public void ApplyTo(ControllerProfile profile, bool rename)
    {
        foreach (var b in WolverineRemapAndProfiles.AllMButtons) profile.Set(b, Get(b));
        if (rename) profile.Name = $"Profil {profile.Slot} · {Name}";
    }

    public string Summary => string.Join("  ", WolverineRemapAndProfiles.AllMButtons.Select(b => $"{b}={WolverineRemapAndProfiles.TargetShortLabel(Get(b))}"));
}

/// <summary>
/// Layouts for the Wolverine V3 Pro's six extra buttons: M1/M2 = the claw bumpers next to LB/RB (index fingers),
/// M3–M6 = the four rear paddles (middle fingers; M3/M5 left, M4/M6 right). The rule every pro layout follows: put the
/// face buttons the right thumb would leave the camera stick for on the paddles. FPS: jump / crouch on the left pair,
/// reload / weapon swap on the right pair; claws for sprint (L3) and melee (R3), the stick clicks that break aim.
/// Action / RPG: dodge and jump on paddles, items on the claws. Racing: gears on paddles. Sources and reasoning in
/// docs/research/REMAP_PRESETS.md.
/// </summary>
public static class RemapPresets
{
    public static IReadOnlyList<RemapPreset> All { get; } =
    [
        new("fps-classic", "FPS · Klasik", "FPS",
            "Call of Duty, Battlefield, DOOM, Halo gibi. Sağ başparmak hiç nişandan kalkmaz: zıpla/eğil sol pedallarda, şarjör/silah değiştir sağ pedallarda; koşu ve yakın dövüş pençelerde.",
            RemapTarget.L3, RemapTarget.R3, RemapTarget.A, RemapTarget.X, RemapTarget.B, RemapTarget.Y,
            "M1 koş (L3) · M2 yakın dövüş (R3) · M3 zıpla (A) · M4 şarjör (X) · M5 eğil/kay (B) · M6 silah değiştir (Y)"),
        new("fps-movement", "FPS · Hareket Odaklı", "FPS",
            "Apex Legends, Titanfall, Warzone gibi hızlı hareketli oyunlar. Zıpla ve kay üst pedallarda (en kolay basılan), şarjör ve silah alt pedallarda; pençelerde koşu ve işaretleme (D-Pad ↑).",
            RemapTarget.L3, RemapTarget.DpadUp, RemapTarget.A, RemapTarget.B, RemapTarget.X, RemapTarget.Y,
            "M1 koş (L3) · M2 işaret/ping (↑) · M3 zıpla (A) · M4 eğil/kay (B) · M5 şarjör (X) · M6 silah değiştir (Y)"),
        new("fps-tactical", "FPS · Taktik / Nişancı", "FPS",
            "Rainbow Six, nişancı tüfeği, yavaş oyunlar. Alt pedallar hassasiyet freni (basılı tutarken nişan stick'i yavaşlar), üstte zıpla/eğil; pençelerde sola/sağa eğilme için D-Pad.",
            RemapTarget.DpadLeft, RemapTarget.DpadRight, RemapTarget.A, RemapTarget.B, RemapTarget.SensitivityClutch, RemapTarget.SensitivityClutch,
            "M1 ← · M2 → · M3 zıpla (A) · M4 eğil (B) · M5/M6 hassasiyet freni"),
        new("action-rpg", "Aksiyon / RPG", "Aksiyon",
            "Banishers, The Witcher 3, Elden Ring, Hogwarts Legacy, Indiana Jones gibi. Kamera elinden bırakılmadan kaçış ve zıplama pedallarda, saldırılar alt pedallarda; pençelerde iyileşme / eşya (D-Pad).",
            RemapTarget.DpadUp, RemapTarget.DpadDown, RemapTarget.B, RemapTarget.A, RemapTarget.X, RemapTarget.Y,
            "M1 iyileş/eşya (↑) · M2 eşya değiştir (↓) · M3 kaç/yuvarlan (B) · M4 zıpla/etkileşim (A) · M5 hafif saldırı (X) · M6 ağır saldırı (Y)"),
        new("third-person-shooter", "Üçüncü Şahıs Nişancı", "Aksiyon",
            "The Last of Us, Gears, Cyberpunk, Red Dead gibi. Siper/kaçış ve etkileşim pedallarda, şarjör ve silah alt pedallarda; pençelerde koşu ve yakın dövüş.",
            RemapTarget.L3, RemapTarget.R3, RemapTarget.B, RemapTarget.A, RemapTarget.X, RemapTarget.Y,
            "M1 koş (L3) · M2 yakın dövüş (R3) · M3 siper/kaç (B) · M4 etkileşim (A) · M5 şarjör (X) · M6 silah (Y)"),
        new("racing", "Yarış", "Yarış",
            "Forza, F1, Need for Speed. Vitesler üst pedallarda (sol düşür, sağ yükselt: çoğu oyunda X / B), el freni ve geri sarma alt pedallarda; pençelerde kamera (View) ve D-Pad.",
            RemapTarget.View, RemapTarget.DpadUp, RemapTarget.X, RemapTarget.B, RemapTarget.A, RemapTarget.Y,
            "M1 kamera (View) · M2 ↑ · M3 vites düşür (X) · M4 vites yükselt (B) · M5 el freni (A) · M6 geri sar (Y)"),
        new("fighting", "Dövüş", "Dövüş",
            "Street Fighter, Tekken, Mortal Kombat. Kombinasyon kolaylığı için iki saldırı tuşu pedallarda; tetikleri pençeye almak tuş kombinasyonlarını kısaltır.",
            RemapTarget.LT, RemapTarget.RT, RemapTarget.X, RemapTarget.Y, RemapTarget.A, RemapTarget.B,
            "M1 LT · M2 RT · M3 X · M4 Y · M5 A · M6 B"),
        new("simple-two", "Sade · İki Pedal", "Genel",
            "Arka tuşlara yeni başlayanlar için: yalnızca üst iki pedal (A ve B). Pençeler ve alt pedallar kapalı, kazara basılmaz.",
            RemapTarget.Disabled, RemapTarget.Disabled, RemapTarget.A, RemapTarget.B, RemapTarget.Disabled, RemapTarget.Disabled,
            "M3 A · M4 B · geri kalanı kapalı"),
        new("all-off", "Hepsi Kapalı", "Genel",
            "Arka tuşların ve pençelerin hiçbiri bir şey yapmaz. Tutarken istemsiz basışlar yaşıyorsan bununla başla.",
            RemapTarget.Disabled, RemapTarget.Disabled, RemapTarget.Disabled, RemapTarget.Disabled, RemapTarget.Disabled, RemapTarget.Disabled,
            "M1–M6 kapalı"),
    ];

    public static RemapPreset? Find(string? id) => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Known games (process name, lower case, without .exe) → the layout to suggest.</summary>
    private static readonly (string Process, string Game, string Preset)[] KnownGames =
    [
        ("nwd-wingdk-shipping", "Banishers: Ghosts of New Eden", "action-rpg"),
        ("tlou-ii", "The Last of Us Part II", "third-person-shooter"),
        ("tlou-i", "The Last of Us Part I", "third-person-shooter"),
        ("doometernalx64vk", "DOOM Eternal", "fps-classic"),
        ("doomx64vk", "DOOM", "fps-classic"),
        ("cyberpunk2077", "Cyberpunk 2077", "third-person-shooter"),
        ("rdr2", "Red Dead Redemption 2", "third-person-shooter"),
        ("witcher3", "The Witcher 3", "action-rpg"),
        ("hogwartslegacy", "Hogwarts Legacy", "action-rpg"),
        ("thegreatcircle", "Indiana Jones and the Great Circle", "action-rpg"),
        ("fallout4", "Fallout 4", "fps-classic"),
        ("acvalhalla", "Assassin's Creed Valhalla", "action-rpg"),
        ("dyinglightgame_x64_rwdi", "Dying Light 2", "fps-movement"),
        ("r5apex", "Apex Legends", "fps-movement"),
        ("cod", "Call of Duty", "fps-classic"),
        ("bf2042", "Battlefield 2042", "fps-classic"),
        ("forzahorizon5", "Forza Horizon 5", "racing"),
        ("forzahorizon4", "Forza Horizon 4", "racing"),
        ("streetfighter6", "Street Fighter 6", "fighting"),
        ("tekken8", "Tekken 8", "fighting"),
    ];

    /// <summary>The game's name and suggested layout for a process name, or null when it is not known.</summary>
    public static (string Game, RemapPreset Preset)? SuggestFor(string processName)
    {
        string p = processName.Trim().ToLowerInvariant();
        if (p.EndsWith(".exe")) p = p[..^4];
        foreach (var (proc, game, preset) in KnownGames)
            if (p == proc && Find(preset) is { } found) return (game, found);
        return null;
    }
}

/// <summary>Per-game automatic profile: when the game's window comes to the front, the pad switches to this onboard slot.</summary>
public sealed class GameProfileRule
{
    public string Process { get; set; } = "";
    public string Game { get; set; } = "";
    public int Slot { get; set; } = 1;
    public string Display => $"{Game}  →  P{Slot}";
}
