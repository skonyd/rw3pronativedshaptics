# Custom firmware: console audio → Sensa (started 2026-11-11)

**Goal:** on an Xbox Series X|S, without a PC, the Wolverine V3 Pro turns the game audio it receives (headset
stream) into Sensa palm haptics, the way RW3's "Sesten titreşim" does on a PC.

**Why firmware:**
- The stock firmware does not do this (E-20261111-08/09).
- No third-party code runs on the console.
- The updater package exposes checksums (E-20261111-10, FIRMWARE_ANALYSIS finding 5).
  The absent resident bootloader leaves its acceptance rules, including any
  additional checks on a custom image, unverified.

**Owner's decision (2026-11-11):** start the work with complete analysis, step by step. Every flash needs a separate,
explicit go from the user.

## Latest offline candidate (2026-11-30)

Read [DMA-fed DSP input](../firmware/DMA_DSP_STREAM.md). The previous mailbox
skipped 33/48 selected blocks; the separate versioned candidate processes all
448 blocks in five bounded scenes. It uses a configured USB/DMA decode window,
an emulator-only original-ISR acknowledgement replacement and a fault-generation
guard. Every DSP state update is compared with independent integer math.
Sixteen connected skip/rearm conditions and a missing-handshake negative are
covered. Three 7308-byte candidate binaries agree exactly; ELF debug metadata
is not reproducible. Four fresh normal/-O stages plus 33 audited report reuses
form the [latest validation](../firmware/validation/20261130-dsp-stream.json).

This still uses emulator-only memory and fixture RAM selectors. It is neither
an integrated runtime command nor a loadable vendor image. Fixed-pitch mapping
remains lossy. Independent output stop, USB reset, further DMA faults and all
hardware bootloader/recovery gates remain open. No flash was performed.

## Foreground-stall safety continuation (2026-11-30)

The [separate supervisor/reset stage](../firmware/FOREGROUND_LEASE_AND_USB_RESET.md)
adds a compiled MRT channel-1 lease with supplied 40 ms policy. It stops a
foreground stall under an available IRQ, preserves game priority and fresh
restart, and explicitly cannot stop under masks or a permanently occupied
decoder. A CPI7 ARM-loop case conserves all observed time and checks 615 IRQ
returns. Nine behavior cases, four install guards and five original USB reset
cases have identical complete normal/-O reports. The reset SDK clears its
descriptors/table; the narrow fixture's application callback returns5, so full
reset recovery is still open. Three 534-byte binaries match exactly. The
[39-contract validation](../firmware/validation/20261130-lease-reset.json)
contains two fresh stages and 37 audited reuses. No physical memory allocation,
real motor stop, complete reset/bootloader or flashable image follows.

## Safety gates (nothing is flashed before gate G3)

The owner has one Wolverine. The current work uses the updater images and
USB traces offline. An SWD probe is a separate debug adapter, such as
[NXP MCU-Link](https://www.nxp.com/design/design-center/software/development-software/mcuxpresso-software-and-tools-/mcu-link-debug-probe%3AMCU-LINK).
It requires identifying the board pads and target voltage. First identify the
board revision and confirm a read-only debug session. If debug access permits
it, take two matching local readbacks and identify the bootloader, application
and persistent settings before considering recovery tests. NXP documents
[read protection that can disable debug access](https://community.nxp.com/t5/LPC-Microcontrollers-Knowledge/tkb-p/lpc%40tkb/label-name/lpc546xx).
The read-only procedure stops if the tool requests unlock or erase. A verified
restore on separate hardware is still open.

### Recovery evidence

The 2026-12-05 read-only check found a normal `1532:0A3F` instance
identified as the 2.4 GHz receiver and no present `1532:110E` bootloader.
Windows validates the locally retained updater's Razer signature. The
application extracted from its retained resources matches the pinned
v2.04.00 bytes. The [Razer support page](https://mysupport.razer.com/app/answers/detail/a_id/14587)
offers the normal updater. A procedure for entering recovery when the
controller application fails to start has yet to be established.

Keep the local updater and stock image for the lab. Verify the target
board revision and a documented or read-only confirmed entry method that
works independently of the application. A stock restore demonstration must
show that independent entry, original firmware programming and verification,
and working USB enumeration after power cycling. A normal update on a
running controller would exercise a different entry route. Any physical
programming still follows the explicit approvals below.

| Gate | Condition to pass | Decided by |
| --- | --- | --- |
| G0 rollback known | How the bootloader is entered (software and by hand), what happens when the app image is broken, which flash regions an update writes and which it never touches (bootloaders) | analysis, then user |
| G1 rollback proven | The official updater reflashes the **original** v2.04.00 on this controller and it works afterwards. This is a flash, but of Razer's own image | user (explicit) |
| G2 patch proven offline | The patched image builds, CRCs/checksums are correct, the changed code passes the unicorn emulator with recorded inputs, and the diff touches only the planned areas | analysis |
| G3 first custom flash | G0–G2 done; the user agrees to the residual risk | user (explicit) |

Rules:
- No blind commands.
- Do not change bootloader regions.
- Keep a copy of the original images: they live only in the user's updater download and are never committed.
- Never distribute modified Razer firmware; the patch tooling may be shared, the images may not.

## Phases

0. **Rollback analysis** (static):
   - The updater's flow: bootloader entry, PIDs, erase ranges, verification.
   - The chip roles.
1. **Audio path analysis** (static):
   - Where GIP audio (message 0x60) arrives in wired mode, and in which format.
   - Whether the NXP haptics MCU sees it, or only the Telink radio/audio SoC.
   - The wireless (dongle) path.
2. **Design:**
   - A small audio → envelope/band analyser that writes the Sensa body-part structs (the same layout the Xbox
     decoder fills).
   - The hook points.
   - Free flash/RAM.
   - A switch to turn it on and off (e.g. a button combo or a Razer command).
3. **Build:**
   - arm-none-eabi toolchain.
   - A patcher that writes the new code into free space plus hooks, and recomputes the Intel HEX and the checksums.
   - Emulator tests.
4. **G1**, then **G3**, then hardware tests (palms and stability), always with the original image ready to reflash.

## Log

Findings go to [EXPERIMENTS.md](EXPERIMENTS.md) as usual. This page keeps the plan and the gate status.

| Date | Step | Result |
| --- | --- | --- |
| 2026-11-11 | Plan written | — |
| 2026-11-11 | Phase 0: updater decompiled (ILSpy, `WolverineV3ProCFU.exe`) | See the findings below. |
| 2026-11-11 | G0: native updater disassembled; failure reports read | Bootloader 1532:110E, updater erase request 0x8000–0x37800. The observed entry route needs a running app. Recovery after app failure remains unknown; no SWD restore has been verified |
| 2026-11-14 | Phase 2: candidate TX tap and ARM worker | Offline-only branch substitution at 0x2315C. Stock PCM and sequential game ownership coexist in replay. Disable and source underrun restore stock PWM. [Trace and evidence](../firmware/AUDIO_HAPTICS_REPLAY.md#arm-tx-tap-and-scheduled-dsp) |

### Remaining work before an image candidate

Run the [pre-flash regression checks](../firmware/README.md#run-the-pre-flash-regression-checks)
on the final application bytes. The first profile preserves stock
startup data, EEPROM behavior, modeled outputs and wireless behavior.
Keep the report with the candidate hash and collect the separate
placement, package, recovery and physical evidence it lists.

For Xbox wireless, the final-image validator now compares Dev2 with the
unchanged Telink radio and dongle images. The
[wireless acceptance procedure](../firmware/README.md#real-xbox-acceptance)
records stock and candidate behavior on the console after recovery has
been established.

The 2026-12-05 [compact prototype](../firmware/README.md#build-the-compact-dev2-stream-prototype)
links the existing stream, boot hook and frame encoder into 2664 text
bytes at the simulator base. Stock reset with an emulator-only handoff and
the active PCM replay pass. This removes 4644 bytes of replay layout
overhead. The separate 534-byte stop supervisor still calls the fixed ABI.
The compact module cannot fit any single uniform fill run in the stock
application. Prove a device allocation and relink the supervisor before
producing a proposed device image.

The replay builds original Cortex-M4 code and changes three sites in emulator
memory: the TX branch, the foreground call and the scatter-to-main pointer.
Its test addresses have no verified allocation on the controller.
The application spans 0x8000–0x37800. Its largest uniform span is
734 zero bytes between the vector content and reset code, compared with
2,906 bytes in the early linked worker. The current publication module is
6,206 bytes including simulator gaps (hash pinned in the latest validation). Fill bytes may
be reserved. The stock scatter table ends its RAM allocations at 0x20013D28
and the initial stack pointer is 0x20027FF8. Their distance alone does not
prove safe space under stack, DMA and runtime usage.
The stock HEX audit validates 194,560 data bytes, all record checksums,
the 0x8401 start address and the decoded SHA-256:

```powershell
python -B tools/firmware/audit_dev2_hex.py <Dev2FW.txt>
```

Choose and verify placement against the stock scatter load, interrupt stacks,
ROM and updater behavior. The reset comparison checks initialization of
private candidate state on dirty RAM and follows stock board init through
modeled external timeouts. It starts at the application vector, after the
resident bootloader boundary. The worker has a foreground callsite candidate
at 0x2F5FA with stock pending game frame priority tested. Extend that
test to the real loop cadence, runtime toggle, stale mailbox behavior and
concurrent ownership with stock rumble/Sensa commands.
Stress missing completions and simultaneous timer/DMA events, and validate
timing and output on a stock trace. Keep the wired NXP path as the first
integration boundary. The dongle's stock USB-to-codec-to-radio-to-I²S
replay and controller-to-dongle voice-to-USB replay now run with
modeled interrupts. The physical inter-chip PCM wiring and full RF
acquisition and clock behavior remain open. Use the executable
[offline suite](../firmware/README.md#run-the-offline-replay-suite)
for stock and candidate comparisons, and the experiment log for its
explicit fixture boundaries.

The [2026-11-29 USB cancellation and independent-deadline replay](../firmware/USB_RECOVERY_AND_TIMELINE.md)
adds receive recovery and USB/word-paced DMA during CPU waits. It does not
prove continuous foreground operation, connected reset or independent motor
stop. The [following continuous-instruction replay](../firmware/FOREGROUND_INSTRUCTION_TIME.md)
adds configured main-loop/IRQ/DSP/Sensa execution with independent USB/DMA
deadlines and disabled old I2C poll quanta. It still supplies CPI/peripheral
responses, does not prove every source block enters the DSP mailbox, and
leaves connected reset, independent stop and physical/full-boot timing open.
The replay module still lives at simulator-only 0x00100000 with private
RAM allocations; no safe real-device placement follows from these tests.
G2 remains open until a bounded application image is assembled and verified.
The package-level checksum evidence leaves resident bootloader acceptance and
recovery after application failure open.

## Phase 0 findings so far (static)

- **Chip roles:**
  - `Dev1FW` (Telink B91, 2.00.03) = **dongle**. It is updated as `UpdateType.FLASH` when a dongle is detected.
  - `Dev2FW` (NXP, 2.04.00) = **controller main MCU**: USB/GIP device, Razer HID, Sensa decoders and motors. It is
    updated through its own bootloader (`UpdateType.Bootloader_110E`).
  - `Flash2FW` (Telink B91) = **controller radio / audio SoC**: pairing, 2.4 GHz, the 3.5 mm jack. It is updated
    as `UpdateType.FLASH` through the controller.
- **Update flow:**
  - The .NET updater extracts the Intel HEX lines to `FW.hex`.
  - The native `Controller_Update_Lib.upgrade_firmware_process` then does the update. `FWUpdaterDLL` exports:
    `OpenDevice`, `GetBootloaderHandle`, `GetDevPIDInBootloader`, `EnterDeviceMode`, `DFUErase(start, end)`,
    `DFUProgram`, `DFUVerify`, `DFUExit`, `DeviceReset`.
  - Verification is checksum only (`VerifyChecksum`, CRC16).
- **Not visible in the package:** the resident NXP bootloader (0x0000–0x7FFF) and the Telink boot area. What
  happens on a crash after boot is therefore unknown.
- **Safety design proposal (for phase 2): a dormant patch.**
  - The new code only hooks in after the stock firmware has booted and enumerated.
  - It stays off until it is switched on at run time (a Razer command or a button combo).
  - The intended runtime default is off after reset. Offline reset and switch
    checks do not prove that an installed candidate will boot or leave the
    update path usable. Startup hooks, memory placement and persistent state
    can fail before the switch is enabled; a power cycle is not proven recovery.
- **Audio path hint:** the NXP GIP metadata declares the headset interface with audio messages 0x60. In wired mode
  the console's headset audio therefore passes through the NXP MCU, the same chip that drives Sensa, so a
  wired-only first version may need just one chip patched. To be confirmed in phase 1.

## G0 result (2026-11-11): software rollback only while the stock app boots

From `Controller_Update_Lib.dll` (x86 disassembly, `upgrade_firmware_process` → `Bootloader_110E` path):
- **Entering the bootloader** (from the running app, Xbox mode):
  - The updater sends the Razer packet **class 0x00, cmd 0x04, arg [0x01]** over WinUSB raw GIP, in the same 0x0F
    tunnel and XOR format as Razer Controller Setup for Xbox.
  - It waits 1 s, then opens the **bootloader as 1532:110E**: HID, 91-byte reports.
  - This PC has the WinUSB 0A3F interface registered. That alone does not
    verify bootloader entry, programming or recovery in the current lab.
- **Erase range:** class **0x10 cmd 0x01** with [start, end] taken from the HEX file: start = the first data
  record, end = the last record's end. For `Dev2FW` that is **0x8000–0x37800**. The bootloader (0x0000–0x7FFF) is
  outside this updater erase request. The resident handler is unavailable,
  so its actual enforcement is not established. Programming and verification
  follow in 0x10-class packets in the updater flow.
- **Recovery when the app does not run: none known.**
  - Razer Insider reports controllers that stayed dead after a controller update failed at ~50 %: no response on
    Xbox, Windows or macOS, and no recovery posted.
  - Those reports do not identify the failed region or prove the resident
    bootloader's behavior. A failed application, power state or another
    component has not been distinguished by a device readback.
  - A hardware boot-entry procedure has not been verified in this project.
- **Consequence for the plan:**
  - A failed custom boot or interrupted flash can leave the observed
    application-dependent update entry unavailable. Its probability and
    alternative recovery paths are unknown.
  - The dormant-patch design limits *run-time* bugs, but not a boot-time mistake or a power loss during the flash.
  - Hardware debug/readback is a candidate recovery investigation, not a
    proven restore path. Board pads, debug access, protection state and
    successful restoration on separate hardware remain unverified.

**G0 status: partial, recovery unverified.** The updater's visible flow is
mapped; resident bootloader acceptance and behavior after an invalid
application are unknown. A successful simulator run does not close G0 or
authorize G1/G3. No controller flash is part of the current work.

Sources:
- https://insider.razer.com/razer-support-45/issue-with-razer-wolverine-pro-v3-firmware-update-75788
- https://insider.razer.com/razer-support-45/wolverine-w3-pro-doesn-t-start-after-update-failure-75841
