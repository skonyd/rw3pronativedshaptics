# Wolverine V3 Pro firmware: full analysis (in progress)

The goal is to understand the controller firmware well enough to build our own. The motivation is console-side
audio → Sensa without a PC; see [../research/CUSTOM_FIRMWARE_PLAN.md](../research/CUSTOM_FIRMWARE_PLAN.md) for the
plan and safety gates.

All of this is static analysis and emulation of Razer's official updater v2.04.00 (`Dev2FW` 2.04.00,
`Dev1FW` 2.00.03, `Flash2FW`).
- **Nothing in this folder was written to a controller.**
- **No Razer binaries or raw disassembly listings are stored here**, only our maps, names, protocols and tools.
- Everything can be regenerated from your own copy of the updater with the scripts in
  [`tools/firmware/`](../../tools/firmware/).

| Image | Chip | Role | Document |
| --- | --- | --- | --- |
| `Dev2FW` | NXP **LPC54605** (Cortex-M4F, 180 MHz). The image carries NXP SDK 2.14 paths `devices/LPC54605/drivers/…` | Controller main MCU: USB (XUSB in PC mode, GIP in Xbox mode), Razer commands, inputs, Sensa decoders, motors | [DEV2_NXP_LPC54605.md](DEV2_NXP_LPC54605.md) |
| `Flash2FW` | Telink **B91** (RISC-V) | Controller radio / audio SoC | [TELINK_B91.md](TELINK_B91.md) |
| `Dev1FW` | Telink **B91** | HyperSpeed dongle | [TELINK_B91.md](TELINK_B91.md) |

The [audio replay](AUDIO_HAPTICS_REPLAY.md) builds and runs an original Cortex-M4
DSP module with stock NXP routines in a controlled simulator. The resident
bootloader, actual peripheral behavior and wireless protocol remain open.

Latest continuation: [DMA-fed DSP ingestion](DMA_DSP_STREAM.md) measures the
legacy mailbox loss (15/48 processed) and checks a separate candidate with all
448 selected blocks, per-block DSP math, configured USB/DMA decode windows,
stale-frame guard negatives and 16 connected EPSKIP conditions. Its
[37-contract validation](validation/20261130-dsp-stream.json) is **four fresh
normal/-O stages plus 33 audited report reuses**, not 37 reruns. This is
simulator-only, fixed-pitch/lossy, not a flashable image or physical equivalence.

The later [foreground lease and USB reset stage](FOREGROUND_LEASE_AND_USB_RESET.md)
adds a compiled experimental deadline for foreground stalls, explicit masked/
busy-stop limits, and original USB reset IRQ/SDK cleanup with application
callback rejection retained. [Latest validation](validation/20261130-lease-reset.json):
39 contracts, two fresh normal/-O stages and 37 audited report reuses. This
does not establish physical motor safety or full application reset recovery.

## Reproduce

```bash
7z x -o<out> WolverineV3Pro_0A3F_FirmwareUpdater_v2.04.00_r1.exe
dotnet run --project tools/firmware/resdump -- <out>/DeviceUpdater.resources <res>
python -I tools/firmware/hex2bin.py <res>/Dev2FW.txt Dev2FW.bin
python -I tools/firmware/dev2_ram_init.py Dev2FW.bin ram_init.bin          # unicorn
python -I tools/firmware/fwmap_arm.py Dev2FW.bin map_dev2 ram_init.bin     # capstone
python -I tools/firmware/dev2_vectors.py Dev2FW.bin
```

`fwmap_arm.py` writes `functions.csv` (address, size, callers, callees, peripherals, strings), `coverage.json`
(every byte classified) and `summary.txt`.

## Build the compact Dev2 stream prototype

The compact link removes the fixed replay ABI gaps from the same DSP,
queue and Sensa encoder code. It still uses simulator-only flash and RAM.
The independent lease uses the fixed layout and stays a separate module.
The compact artifact is an input to the replay below.

```powershell
$lab = 'TestResults/firmware-lab'
$zig = "$lab/zig/ziglang/zig.exe"
$env:PYTHONPATH = "$lab/deps"
& tools/firmware/build_audio_stream_replay.ps1 -Zig $zig -Output "$lab/compact-review-fixed"
& tools/firmware/build_audio_stream_replay.ps1 -Zig $zig -Output "$lab/compact-review-candidate" -Compact
& tools/firmware/build_audio_lease_replay.ps1 -Zig $zig -Output "$lab/compact-review-lease"
python -B tools/firmware/replay_compact_dev2_stream.py "$lab/images/Dev2FW.bin" `
    "$lab/compact-review-fixed/audio_haptics_stream.bin" "$lab/compact-review-fixed/audio_haptics_stream.elf" `
    "$lab/compact-review-candidate/audio_haptics_stream_compact.bin" `
    "$lab/compact-review-candidate/audio_haptics_stream_compact.elf" `
    "$lab/compact-review-lease/audio_haptics_lease.bin"
```

The replay follows the stock reset vector through scatter load and the
compact boot hook. It compares dirty boot, default-off behavior, PCM
through the tap, snapshots and encoded Sensa frames with the fixed build
and independent oracles. Only emulator memory carries the boot redirect.
The footprint report compares raw fill runs and the stock scatter ranges
against the prototype. A fill run alone provides no allocation evidence.
The 2,664-byte compact text exceeds the largest observed run of 734 bytes.

## Validate the final Dev2 application image

Give the validator the exact application file intended for installation.
It accepts a contiguous Intel HEX `.hex` or `.txt` with the recorded
application start address and record checksums, or a `194560`-byte
application `.bin` starting at `0x8000`. The end address is `0x37800`
exclusive. The stock reference must match Dev2 v2.04.00.

```powershell
$lab = 'TestResults/firmware-lab'
$env:PYTHONPATH = "$lab/deps"
python -B tools/firmware/validate_dev2_image.py "$lab/images/Dev2FW.txt" `
    --stock "$lab/images/Dev2FW.bin" --wired-capture "$lab/wired.pcap" `
    --pc-capture TestResults/usb-capture-modeswitch/modeswitch.pcap --pc-address 17
```

For a custom application, replace the stock input with the final candidate
file and pass `--manifest <changes.json>`. The manifest contains the
`stock_sha256`, `application_sha256` and an array named `regions`. Each
region has integer `start` and `end_exclusive` addresses and a text
`purpose`. Review the permitted ranges against the intended linked layout.
Both the input-file hash and the decoded application hash appear in the
JSON report, including on a missing-manifest failure. Every changed byte
must fall inside a declared range.

The validator starts at the supplied reset vector and follows original ARM
execution through two modeled I²C startup transactions. Separate USB
fixtures then compare wired Xbox control traffic with the recorded traffic
and reject PC descriptor differences beyond the stock fixture's known
endpoint differences. These runs use the supplied application bytes
without mounting the experimental DSP module. Use
`--require-wired-recovery` if fresh Xbox EP3 audio on both sides of a USB
reset is a required acceptance condition. The current capture stops
at that boundary.

The report separates offline acceptance from device installation,
resident bootloader execution and independent rollback. The read-only
recovery inventory checks present Windows device IDs and the local
updater's Authenticode signature.

```powershell
& tools/firmware/inspect_dev2_recovery.ps1 -StockUpdater "$lab/updater.exe"
```

Device enumeration records which interface Windows sees. Proving that a
failed application can be restored requires independent recovery evidence
from the controller. See the
[recovery plan](../research/CUSTOM_FIRMWARE_PLAN.md#recovery-evidence).

## Verify wireless Xbox compatibility

Add `--wireless-images "$lab/images" --dongle-capture "$lab/dongle.pcap"`
to the final Dev2 image validator above. The lab capture uses dongle
address 9. Use `--dongle-address` if the address differs. This checks
stock hashes for both `Dev1FW.bin` and `Flash2FW.bin`, compares the
dongle's relocated USB endpoints with a Windows capture and runs the
stock RF retry/reply fixture. It compares the actual candidate Dev2
image with stock for SPI control, I²S clock/receive boundaries and
analog trigger reports. A modeled mismatch fails the command. The
analog check exercises the NXP report builder and USB fixture. Radio
delivery of those reports is a separate physical check.

### Real Xbox acceptance

After approved installation and proven rollback, run these checks first
with stock firmware and then with the candidate on the same Xbox and
adapter. Keep the controller's USB cable disconnected during each run.
Repeat candidate checks with audio-to-haptics enabled when available.
Record console model and OS version, game and settings, firmware hashes,
test results, and any disconnects or audible interruptions.

| Check | Observe and compare with stock |
| --- | --- |
| Cold start | Turn the controller and console fully off. With the adapter attached, start both and confirm that the controller can navigate the Xbox dashboard and enter a game. |
| Controller reconnect | Power-cycle the controller mid-session and verify input resumes with the same pairing. |
| Adapter reconnect | Unplug and reconnect the adapter and verify the controller is accepted again without using its cable. |
| Buttons and analog input | Check buttons, sticks, both triggers across their travel, and neutral on release. |
| Headset audio | Compare headset playback in both ears and microphone input, including after reconnect. |
| Game rumble | Check stock game-driven feedback during gameplay and confirm it stops on pause or disconnect as it does on stock. |

The offline JSON leaves these physical checks as `not_run`. Actual RF
timing, console acceptance and any licensing handshake require real
console evidence. Use the [firmware recovery plan](../research/CUSTOM_FIRMWARE_PLAN.md#recovery-evidence)
before a physical candidate installation.

## Run the pre-flash regression checks

Use `--preflight` for the first stock-preserving Dev2 candidate. It
requires the wired PC and Xbox captures and the pinned stock wireless
images with a dongle capture. Start with the stock image to verify the
local fixtures.

```powershell
$lab = 'TestResults/firmware-lab'
$env:PYTHONPATH = "$lab/deps"
python -B tools/firmware/validate_dev2_image.py "$lab/images/Dev2FW.txt" `
    --stock "$lab/images/Dev2FW.bin" --wired-capture "$lab/wired.pcap" `
    --pc-capture TestResults/usb-capture-modeswitch/modeswitch.pcap --pc-address 17 `
    --wireless-images "$lab/images" --dongle-capture "$lab/dongle.pcap" `
    --preflight > "$lab/dev2-preflight-stock.json"
```

For a modified image, use the final application file as the positional
argument, add its reviewed `--manifest`, and retain the JSON report with
that exact file. This profile expects stock initialized data, EEPROM
fallback bytes and matching behavior in the scenarios below. An
intentional change to one of these behaviors requires a test of the new
contract.

| Check | Offline evidence |
| --- | --- |
| File and startup | Hashes, exact application length, changed flash ranges, vector targets, modeled I²C startup, and stock initialized RAM and zeroed BSS with two dirty RAM patterns. |
| Wired PC and Xbox | Separate USB class fixtures check captured control traffic and the PC descriptor comparison. Fresh wired Xbox EP3 audio before and after reconfiguration remains blocked with the current fixture. |
| Wireless Xbox | Stock Telink image integrity, dongle capture, RF retry fixture, and Dev2 SPI, I²S and trigger-report regressions. |
| Settings and calibration | Factory fallback byte comparison, valid and damaged EEPROM inputs, gain and calibration behavior, and interrupted profile writes using ten page-boundary snapshots and three partial-page cases. |
| Audio and actuators | Modeled PCM DMA ordering, descriptor reuse, gaps and silence after underrun. Palm and trigger Sensa register-level PWM, including channel isolation and trigger expiry. The PCM tests start at an initialized producer fixture. |
| RGB and watchdog | RGB serialization against an independent oracle with both DMA completion orders. Main-loop watchdog feeds and a modeled reset request when feeds stop. |

The JSON uses `passed`, `failed`, `not_run`, and `blocked` under
`preflight.checks`. Exit **1** means a check failed. Exit **2** with a
JSON report means the runnable checks passed and installation remains
blocked. Invocation errors also return **2**, with usage on stderr
before a report is produced. `--require-wired-recovery` additionally
makes missing EP3 PCM a test failure. The existing CLI without
`--preflight` still returns **0** for its configured offline checks.

Before a physical custom flash, establish the production package and
resident bootloader behavior on the target board, prove stock restore
with the application unable to start, and review flash/RAM ownership
through runtime and interrupt activity. Run feature-specific tests
with the feature enabled in the final application. Physical acceptance
also covers wired PC/Xbox cold boot and reconnect, battery and suspend,
settings persistence, motor bounds and shutdown, and normal game
rumble alongside candidate output. Follow the
[recovery evidence requirements](../research/CUSTOM_FIRMWARE_PLAN.md#recovery-evidence)
and the [real Xbox acceptance procedure](#real-xbox-acceptance).

## Run the offline replay suite

Install Unicorn 2.1.4 in the Python environment and have Zig 0.15.2
available. Use the local stock images and the two original USBPcap
captures with independently verified 48 kHz stereo PCM16. Build the
simulator module with the stock-and-DSP build script, then run the suite.

```powershell
$lab = 'TestResults/firmware-lab'
& tools/firmware/build_audio_replay.ps1 -Stock "$lab/images/Dev2FW.bin" -Output "$lab/suite-build"
python -B tools/firmware/run_simulator_suite.py "$lab/images" "$lab/suite-build/audio_haptics.bin" "$lab/wired.pcap" "$lab/dongle.pcap" --active-stereo-excerpt 3000
```

The default suite now has 36 stages. To include the two optional stream
candidate stages (38 total), build `build_audio_stream_replay.ps1`, then pass
both `--stream-dsp <audio_haptics_stream.bin>` and `--stream-elf
<audio_haptics_stream.elf>`. Keep the legacy binary as the positional DSP input;
the two versions have different memory contracts. Exact commands and limits:
[DMA stream reproduction](DMA_DSP_STREAM.md#reproduce-and-provenance).
Add `--lease-dsp <audio_haptics_lease.bin>` with both stream inputs to run
the independent supervisor and its combined USB reset/DMA/DSP test (40 stages).
Add `--usb-class-guard <usb_callback_guard.bin>` for captured wired Xbox
descriptors, command handling and reconfiguration through the stock and
guarded application callbacks (41 stages with all modules).
Add `--pc-usb-capture <PC capture>` and the matching `--pc-usb-address`
to run the PC descriptor/reset comparison as stage 42.

To build the simulator modules and run all stages from the repository root:

```powershell
$lab = 'TestResults/firmware-lab'
$zig = "$lab/zig/ziglang/zig.exe"
$build = "$lab/full-replay-build"
$env:PYTHONPATH = "$lab/deps" # Use the lab's local Python packages on this machine.
& tools/firmware/build_audio_replay.ps1 -Stock "$lab/images/Dev2FW.bin" -Zig $zig -Output "$build/legacy"
& tools/firmware/build_audio_stream_replay.ps1 -Zig $zig -Output "$build/stream"
& tools/firmware/build_audio_lease_replay.ps1 -Zig $zig -Output "$build/lease"
& tools/firmware/build_usb_callback_guard.ps1 -Zig $zig -Output "$build/guard"
$modules = @('--stream-dsp', "$build/stream/audio_haptics_stream.bin",
             '--stream-elf', "$build/stream/audio_haptics_stream.elf",
             '--lease-dsp', "$build/lease/audio_haptics_lease.bin",
             '--usb-class-guard', "$build/guard/usb_callback_guard.bin",
             '--pc-usb-capture', 'TestResults/usb-capture-modeswitch/modeswitch.pcap',
             '--pc-usb-address', '17')
python -B tools/firmware/run_simulator_suite.py "$lab/images" "$build/legacy/audio_haptics.bin" `
    "$lab/wired.pcap" "$lab/dongle.pcap" @modules --active-stereo-excerpt 3000 --output "$lab/full-replay"
```

Repeat `--only-stage NAME` to select individual regressions. For example,
select `nxp-usb-lease-reset` and `nxp-usb-class` to run the two reset
integrations. Each subprocess has a wall-clock limit of 1,800 seconds by
default, configurable with `--stage-timeout`. A timeout produces a failed
stage and a log while the suite continues.

The PC stage reproduces 18-, 9- and 327-byte control reads before and
after reset under two supplied ROM data bytes. It reports differences
in EP0 packet size, endpoint numbers and their XUSB descriptor aliases.
The ROM values are simulator inputs and the resident bootloader is absent.

`summary.json` records unverified coverage separately from passed stage
assertions. Add `--require-wired-recovery` to require fresh EP3 audio both
before and after a configured reset. That gate currently fails with the
stored wired trace. It also enables the stock class stage without a guard.
The resident bootloader, failed-application recovery, physical peripherals,
console authentication and a device-installed custom image remain outside
offline acceptance.

The default USB addresses are 1 for wired and 9 for HyperSpeed. Pass
`--wired-usb-address` and `--dongle-usb-address` for other captures.
The stereo excerpt starts at slot 3000 in the lab captures. Omit
`--active-stereo-excerpt` or pass a verified active stereo index when
using different traces. The runner derives both NXP PCM inputs from the
supplied captures and rejects missing audio, the wrong slot width and
sequence gaps. It writes individual reports and a `summary.json` under
`$lab/suite`. Check both `complete` and `passed`. Firmware, packet data
and full local reports remain under ignored `TestResults/`.

The suite covers currently modeled paths, including the stock and
candidate NXP runs, Telink boot and audio, RF retry, controller SPI,
I²S, the voice encoder/RF/decoder/USB IN path, captured voice framing
with malformed controls, and the ADC-to-USB descriptor and completion
path. The [startup I²C replay](AUDIO_HAPTICS_REPLAY.md#register-driven-startup-i²c-peers)
checks stock configuration, transport failures and retry using explicit
synthetic peers and original interrupt handlers.
The [basic Cortex-M IRQ replay](CORTEX_M_IRQ.md) separately checks
memory-backed exception frames, mask/priority behavior and the original
startup handlers. It retains the direct vector-call regression.
Its bounded FP extension separately checks eager/lazy frames, nested
preservation and the original Sensa timer vectors. Shared NXP audio
Replay and core fixtures now assert an explicitly selected Cortex-M4;
see the IRQ report for the corrected Unicorn CPU selection.
The [DMA/DSP extension](DMA_DSP_PREEMPTION.md) adds original DMA/I²S/TX
delivery during the compiled worker and nested motor IRQs without a
host CPU-context restore. Its write-only register readback remains an
explicit fixture; that reference still uses host-assembled frames.
The new [compiled publication path](COMPILED_SENSA_PUBLICATION.md) packs
and publishes its own candidate Xbox frames with accepted-game ownership,
protected decoding and source-age checks. The decoder-only helper now
also explicitly selects M4. Other standalone legacy helpers are not
claimed to have changed CPU model by this increment.
The [stock-clock replay](STOCK_CLOCK_REPLAY.md) drives the publisher's
counter through original MRT stores and shares a virtual schedule with
the initialized motor timers. A masked-event test exposes counter lag;
the foreground safeguard is not an independent wall-clock watchdog.
Instruction time, full main-loop tasks and physical timing remain open.
The [WWDT/header stage](WATCHDOG_AND_LOOP_GATE.md) adds stock watchdog
setup, masked feed, warning IRQ and the main loop's counter gate. It
detects terminal reset requests and shows that an enabled warning ISR
can keep feeding WWDT during a foreground stall. Actual IRQ0 setup and
reset/recovery remain open; this is not an independent audio-only stop.
The [foreground/GPIO stage](FOREGROUND_LOOP_REPLAY.md) executes whole
iterations in one explicit raw-gate fixture and reaches the original
Sensa dispatcher from the loop. Strict byte inputs, stock comparisons,
runtime packet checks and mono/stereo PWM controls keep unknown devices
from silently becoming a pass. The other gates still stop at I2C and
full production boot/timing remain open.
The separate [foreground I2C stage](FOREGROUND_I2C_REPLAY.md) executes
original callback registration, SDK transfers and real IRQ17 handling in
a second raw-gate state. Seven stock/inactive-candidate pairs compare
successful setup, identity retries and original timeout cleanup. Two
remaining states now stop at FLEXCOMM9; full boot and physical timing
remain open. Busy-wait clock quanta are explicitly supplied, not CPU cycles.
The [RGB/SPI continuation](RGB_SPI_REPLAY.md) supplies a strict eight-entry
SPI9 FIFO, original global DMA/reset and RGB setup, real TX/RX descriptor
chains and paired IRQ callbacks. It compares RGB bytes with an independent
symbol oracle and exercises shared SPI/I2S completion during haptics.
Stock error callbacks can set ready without sending data; this is retained
as a failure of ready-only evidence, not a successful delivery. Selected
GPIO states are covered. The later [GPIO/busy-wait extension](GPIO_BUSYWAIT_REPLAY.md)
follows the high-input latch write and original delay with supplied
instruction budgets. The falling path exposes a different I2C controller
and unverified slave 0x1A. The later [FLEXCOMM2 release stage](I2C_RELEASE_REPLAY.md)
executes its original initialization/IRQ and low write with a synthetic
write-only sink. Physical peer/timing and full-audio NACK recovery at
0x9FB2/0x400A000C remain open.
Voice framing is checked against every captured endpoint-0x87
packet, including host grouping and sequence wrap; its background-level
PCM is not a reference for the synthetic microphone tone.
The physical inter-chip audio route,
live timing, GPIO and analog board behavior, console authentication,
and the resident bootloader need further evidence.

The [ADC-B continuation](ADC_B_FOREGROUND_REPLAY.md) supplies strict
channel-8 conversion/readiness inputs while executing the original
configuration, polling, clipping and averaging code. Longer stereo/mono
and NACK fixtures now return; missing data retains an explicit reset
boundary. No physical ADC timing or full calibration is proven.

The [ADC recovery continuation](ADC_RECOVERY_REPLAY.md) now executes
original power fallback and full 0x90E0 pin/clock/calibration setup.
It checks recovery to fresh data, failed startup and stale-data averaging.
That stage's ADC-A contract stops at 0x1982C; calibration waits still
lack concurrent peripheral time. This is not physical reset validation.

The [unified ADC A/B stage](ADC_DUAL_SEQUENCE_REPLAY.md) now follows that
A-start through original startup/foreground scans, per-channel fault and
fresh recovery, queued trigger reports, and combined Sensa/audio paths.
Original stale raw/uninverted failure values remain recorded, with no
physical fault claim. Simultaneous sequence timing remains unsupported.

The [calibration-time extension](CALIBRATION_TIME_REPLAY.md) now advances
supplied MRT/motor/WWDT time during original 1FF70/IRQ work. It shares
fractional phase with D620 and supplies DMA completion deadlines to original
handlers. The [USB0 OUT extension](USB_AUDIO_OUT_REPLAY.md) now delivers
captured wired packets through the stock descriptor and IRQ28 at supplied
deadlines. Concurrent I²S FIFO pacing, all-CPU timing and independent
elapsed-time stop remain open. The [USB0 validation](validation/20261128-usb-audio-out.json)
covers this one stage in normal, optimized and suite-runner modes.

The [extended USB-arrival stage](USB_ARRIVAL_REPLAY.md) adds strict
capacity/completion controls, 64 recorded packets to I2S and original
USB-to-DMA/Sensa acceptance. The [cancel and independent timeline extension](USB_RECOVERY_AND_TIMELINE.md)
adds nine original cancellation scenes on stock/disabled, five descriptor
guards and six USB/48k DMA streams during original waits. Mask-release losses
and disabled-hook CPU overhead remain visible; this is not all-CPU timing
or a new autonomous foreground/Sensa run. The [following foreground extension](FOREGROUND_INSTRUCTION_TIME.md)
now runs observed foreground/ISR instructions, original DSP/Sensa and 440 PWM
deadlines per scene, with old I2C time injections disabled and complete shared
clock accounting. Stereo/mono/idle and stock/disabled controls remain distinct
from physical timing or full boot. The [latest validation](validation/20261129-foreground-time.json)
covers 33 contracts: one fresh normal/-O stage and 32 audited report reuses.
The [preceding cancellation/timeline validation](validation/20261129-usb-timeline.json)
covers 32 contracts: two fresh normal/-O stages and 30 audited report reuses,
not 32 reruns. Connected EPSKIP/reset and elapsed-time output stop remain open.
The [preceding combined validation](validation/20261128-usb-arrivals.json)
covers 30 contracts: two fresh USB stages and 28 audited report reuses,
not 30 reruns. It retains and freshly reconciles the separate USB0 base
stage and its original provenance. Its earlier independent-clock/cancel
boundaries are narrowed by later stages; connected reset, further input-path
coverage and independent elapsed-time output stop remain open.

The [preceding 2026-11-28 calibration-time suite validation](validation/20261128-calibration-time.json) covers
28 contracts: one fresh normal/optimized calibration-time stage and 27 audited
unchanged report reuses, not 28 reruns. The [preceding A/B validation](validation/20261128-adc-dual.json)
keeps its own one-fresh/26-reused provenance. The [preceding recovery validation](validation/20261128-adc-recovery.json)
keeps its own one-fresh/25-reused provenance. The [preceding ADC-B validation](validation/20261128-adc-b.json)
keeps its own one-fresh/24-reused provenance. Input/source hashes and the
unchanged DSP module provenance remain recorded.

The [preceding release validation](validation/20261127-release-i2c.json)
covers 24 contracts: one new normal/optimized stage and 23 audited
reused reports, with unchanged input/runtime/module provenance. The
full-audio NACK boundary is explicitly not a completed recovery.

The [preceding GPIO validation](validation/20261123-gpio-delay.json)
covers 23 stages: four fresh executions and nineteen audited unchanged
report reuses, not 23 new runs. Affected prior reports and complete
normal/optimized GPIO reports match; input/source hashes and unchanged
module provenance are retained. The preceding
[full RGB validation](validation/20261123-rgb-spi.json) preserves its
original 22-stage run. The RGB stage has 780 codec cases,
four initial gate states, five audio cases and explicit failure boundaries.
The [I2C summary](validation/20261122-loop-i2c.json) retains the earlier
21-stage result and its execution-recovery metadata.
The [earlier loop summary](validation/20261122-loop.json) retains the
20-stage result with its original missing-I2C controls. The
[watchdog summary](validation/20261122-watchdog.json) retains the 19-stage
result and terminal reset guards. The
[clock summary](validation/20261122-clock.json) retains the 18-stage
result and separate silent-PCM motor references. The
[publication summary](validation/20261122-publication.json) retains the
17-stage run and three reproducible module builds. The
[DMA summary](validation/20261122-dma-preemption.json) retains the earlier
16-stage result and DMA/worker results. The [FP summary](validation/20261122-fpu.json)
retains the 15-stage result, core/FP contracts and six timer comparisons.
The [basic IRQ summary](validation/20261121-exceptions.json)
retains the earlier 14-stage result and its CPU-selection limitation.
The [startup summary](validation/20261121-startup.json) retains the
earlier 13-stage run and register-peer controls.
The [earlier voice summary](validation/20261121-voice.json)
preserves that 12-stage result and voice checks without
firmware images or raw packet payloads. Its explicit unverified fields
remain part of the result.
