# Windows app — build, install, update

## Local desktop setup — 2026-11-08

The current Release was published framework-dependent (uses the installed x64 .NET 10 Desktop runtime), copied to `C:\Users\fakir\AppData\Local\Programs\RW3ProNativeDSHaptics`, and launched successfully through `C:\Users\fakir\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\RW3 Pro Haptics.lnk`. Shortcut target, working directory, embedded icon and EXE hash were checked. This local copy is not an installer registration or a signed public release; subsequent development builds require republishing/copying to update this installed copy.

2026-11-09: updated to `70b0650`. The Release was published framework-dependent (`-r win-x64 --self-contained false`) to `TestResults/install-publish-20261109`, its `--self-test` passed, and it was copied by `TestResults/install-20261109.cmd`. The script runs through `explorer.exe`, because a copy made from a Claude/Codex shell lands in the package store: see the packaged-app section below. The previous copy is in `RW3ProNativeDSHaptics.backup-20261109`. Checks: the exe/dll were byte-identical, the installed copy's `--self-test` passed, and a Start-menu launch ran from the installed path and auto-started the saved mode.

`Assets/AppIcon.svg` is the editable vector source. `tools/build-app-icon.ps1` uses Windows WPF rendering to regenerate `Assets/App.ico` (16/24/32/48/64/128/256px) and `AppIcon.png`, without external image dependencies. The icon is embedded in the EXE, used by the main window/tray and referenced by the Inno Setup script. Release publish and published `--self-test` pass; the installed app's real window/title icon and combined Native demo were visually checked. This packaging check does not add physical motor/game-fidelity evidence.

**Technology:** .NET 10 WPF, WinForms NotifyIcon, NAudio WASAPI loopback, XInput 1.4 (Windows 11).
The app UI is functional independently of the Razer native PCM research blocker.

## Development
```powershell
dotnet restore src/RW3ProNativeDSHaptics/RW3ProNativeDSHaptics.csproj
dotnet run --project src/RW3ProNativeDSHaptics/RW3ProNativeDSHaptics.csproj
```
`dotnet publish ... -c Release -r win-x64 --self-contained true` produces runtime-bundled Windows output. Use Windows 11 or GitHub windows-latest runner; Linux cannot run WPF.

## Tray behaviour
Double-click executable => window. Close/X => hides to tray, process remains. Tray double-click => opens. Right-click => Open, Normal Rumble, Audio-to-Haptics, Native (experimental), Exit; update controls are in Ayarlar. Exit resets any active controller vibration.

## Capability statuses
- Normal: game handles its own native rumble; app can send short optional XInput test.
- Audio: WASAPI loopback drives **standard XInput motors**; do not confuse with first-party Sensa HD.
- Native: explicit opt-in experimental 4ch/48k UAC rear-channel capture to two **lossy v2 Interhaptics parametric outputs** (target 5ms amplitude/frequency/transient updates). Raw Razer PCM hardware sink is not implemented or physically verified; the UI reports that blocker instead of pretending to reproduce original game effects.

## Release workflow
Push to `main`: Windows build + upload artifacts portable ZIP, installer EXE, SHA256.
Create semver tag `v0.1.0`: same build and GitHub Release assets published by Actions.
Installer is user-scoped via Inno Setup; portable ZIP adds `portable.flag` and stores settings in `data/`.
App queries `https://api.github.com/repos/skonyd/rw3pronativedshaptics/releases/latest`. It downloads the matching artifact and corresponding `.sha256`, checks hash before allowing opening installer or ZIP location. Portable update is deliberately manual replacement of extracted folder; auto-self-replace is NOT provided in v0.1.0.

**Unsigned-build warning:** Without a code-signing certificate Windows SmartScreen may warn. Do not bypass SmartScreen or claim binaries are signed. Build script intentionally uses no secrets for local release checking; publishing GitHub Releases uses Actions token.

## CI and hardware acceptance boundary
Pull requests and pushes to main run the deterministic contract suite, Windows WPF build, self-contained x64 publish and published-executable `--self-test`. Then the portable ZIP and installer are built and smoke-tested (ZIP extraction + per-user install/uninstall). CI can run without DualSense, Wolverine, Synapse or licensed Interhaptics DLLs. Follow [device acceptance runbook](DEVICE_TEST_RUNBOOK.md) for required physical motor, source-provenance, game-impact and latency tests before claiming hardware-ready output.

## Current UI (2026-11-07)

One Genel/Test/Ayarlar window; selected/saved modes auto-run and retry missing prerequisites every 5 seconds. Test offers 23 synthetic demos for Wolverine or DualSense. DualSense reference is Exclusive PCM16 only with no automatic Shared fallback. Separate expert and A/B windows were removed; retained library tools are not exposed in the current UI. Native source activity never proves game provenance or physical HD.

## RGB and Keys pages (2026-11-29)

Rebuilt to be calm and picture-led after the 2026-11-25 version was judged too busy. Both pages are drawn around a vector
Wolverine V3 Pro (`PadArt.cs`) traced from the proportions of Razer's product photos (black model). No photo files are
bundled.

- **RGB.** The V3 Pro has one Chroma zone, the RAZER wordmark between View and Menu (four LEDs). Razer lists a single
  "status indicator powered by Razer Chroma", and reviews describe a glowing Razer symbol. The old demo's 16 LEDs
  along the grips do not exist and were removed. The page shows the pad with the wordmark lit as the effect will
  light it, an on/off switch and the three effects the pad actually shows: Static (with colour), Spectrum, and Wave
  (with speed). Brightness and a save-to-pad switch sit below. Breathing, Reactive and Starlight are accepted by the
  pad but show nothing in its firmware (E-20261129-95..97), so they are not offered.
- **Keys → Arka tuşlar.** Follows Xbox Accessories and Razer Controller Setup for Xbox: the back of the pad, seen as held,
  with a callout per M1–M6 naming its job. Click a button or its callout, then pick the job from grouped tiles; it is
  written to the pad at once. With nothing picked, the side panel holds the ready layouts (a ✓ marks the one the profile
  matches) and per-game profiles. Profile 1–4 and the profile's name are at the top. A badge beside the title says
  whether the pad really holds the profile: **Kolda** only when the pad answered every write with "accepted";
  **Kola yazılmadı** when a write failed or got no answer; **Gönderildi, doğrulanamadı** where answers cannot be read
  (PC mode, Windows' GIP stack). The preset's ✓ is green only when the pad holds it. Picking a profile writes the whole
  profile, and every (re)connect writes all four (2026-12-05: remaps made while RW3 could not reach the pad stayed
  only in RW3's settings, and the ✓ showed them as done).
- **Keys → Kısayollar.** One list: every ready RW3 shortcut is a row with an on/off switch, whether added yet or not, and
  the user's own shortcuts follow. Click a row's keys to change them. Clashes with another enabled shortcut are refused.
  "＋ Yeni kısayol" opens a small editor. The pad's own Fn shortcuts are listed beside it, read-only.

Checked on the pad: Static, Spectrum and Wave (2026-11-29); remaps written with "Kola tekrar yaz" (2026-12-05, all six
Disabled, the pad then sent no button). Keyboard keys or combos on M buttons: the pad cannot tell RW3 which M button
was pressed (E-20261205-98), so at most one M button per profile could be turned into such a key.

## Started from a packaged app (Claude / Codex desktop) — 2026-11-09

The Claude and Codex desktop apps are MSIX packages. Processes they start (their terminals, `dotnet run`,
`Start-Process`) get Windows file/registry redirection: writes under `%LOCALAPPDATA%` land in
`%LOCALAPPDATA%\Packages\<package>\LocalCache\Local\…` and HKCU writes in the package's private hive.
For RW3 this produced three diverging copies of `settings.json` and `rw3.log` (real folder, Claude store,
Codex store); autostart and the HidHide restore file are affected the same way. Measured: a process started
from the Claude app is redirected **without** a package identity (`GetCurrentPackageFullName` = none), so
the API check alone is not enough.

`PackageContext` (called first in `App.OnStartup`): package identity **or** a write-probe (a token written
under `%LOCALAPPDATA%\RW3ProNativeDSHaptics` that shows up in `Packages\*\LocalCache`) ⇒ on a plain start
(no arguments) RW3 relaunches itself through `explorer.exe`, which starts it as an ordinary desktop process
(verified: direct start redirected to `Claude_…`, explorer start not redirected), and exits. Loop guard: a
second attempt within 20 s continues with a log line. Starts with arguments (UAC restarts, autostart,
`--self-test`) are never relaunched. Tools/agents should start RW3 with `explorer.exe "<path>\RW3ProNativeDSHaptics.exe"`.
