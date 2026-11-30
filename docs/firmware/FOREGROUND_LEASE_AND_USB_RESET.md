# Foreground-stall lease and USB reset continuation

2026-11-30. Two new offline replay contracts extend the
[DMA stream candidate](DMA_DSP_STREAM.md). No controller, driver or service was
changed. Neither module is used by the desktop app or placed in real flash/RAM.

## A separate elapsed deadline can stop stalled audio publication

The 250-counter-tick safeguard in the publisher cannot execute when foreground
work stalls. Our separately compiled supervisor arms MRT channel 1 after an
actual new nonzero publication. It uses a one-shot hardware-counter model,
rather than waiting for the software counter to reach 250. Its IRQ wrapper
preserves the interrupted context and tail-calls the original MRT vector
`0x1485D`, retaining stock channel-0 counter handling.

This is an explicit **40 ms experimental policy at supplied 96 MHz**, relative
to the candidate publisher's 12-counter-tick cadence. The fixture must prove
channel 1 unused before installation. Real channel availability, clock behavior
and a suitable production timeout remain unverified. The initial 100 ms trial
was rejected as insufficient output evidence: the single supplied effect had
already settled naturally, so enabled/disabled PWM did not differ. The 40 ms
test requires a real output difference against the disabled supervisor.

On expiry the handler calls the existing compiled publisher with its input
temporarily disabled, under a preserved PRIMASK. The original Sensa dispatcher
decodes silence. It restores the user's input selector, flushes private stale
input, and permits later fresh input/foreground work to restart normally. It
does not assume a guessed PWM register value is physically safe. Pending or
latched game feedback retains ownership and its exact pre-copy-source/retained
tail oracle. An occupied decoder is not re-entered: stop is counted as deferred
and retried after one supplied millisecond.

| Condition | Observed result |
| --- | --- |
| Supervisor disabled, stalled foreground | No stop is reported; retained palm output is the positive control |
| Supervisor enabled, stalled foreground | One silence publication at the supplied deadline; subsequent palm PWM differs from disabled and settles; triggers remain zero |
| New publication before deadline | Lease renewed; old deadline does not fire |
| Fresh source after a lease stop | Output restarts and a new lease expires independently |
| PRIMASK, BASEPRI or NVIC blocking MRT | No stop while blocked; pending deadline executes only after release, even though software counter is below 250 |
| Occupied decoder with consumer IRQs blocked | Six explicit deferrals; stop completes after those IRQs resume |
| Original-handler game packet pending | No audio silence overwrites it; original foreground later decodes the preserved game frame |
| Empty/oversized supervisor, wrong clock or occupied channel | Installation rejected before changing the foreground hook |

The nine behavioral cases use a cooperative peripheral event schedule; CPU
instruction cost is not charged in those cases. A **separate instruction-timed
stall** supplies real ARM countdown loops instead of main-loop work, while
original timer handlers and the compiled supervisor run. Every observed
foreground/handler instruction advances the shared CPI7 clock with no old I²C
poll-time injections. It checks fractional conservation and exception unwinding.

The timed case observes 709,280 instructions, 4,964,960 bus cycles, 615 checked
IRQ returns and six fault-loop calls (120,000 countdown iterations). It arms at
cycle 147,588 and completes the stop at 4,037,530: **49,942 supplied cycles after
the 3,840,000-cycle deadline**, approximately 0.52 ms of modeled service time.
The software counter ends at 50, independently of its old 250 threshold.
These are model results, not physical latency, ISR worst-case bounds or proof
that a real motor stopped.

## Explicit limits of this stop

An IRQ-driven supervisor cannot execute while its interrupt is masked or the
decoder remains occupied. Those negative cases are retained, not labeled
successful bounded motor stops. Hardware-independent shutdown during a global
mask, real actuator response, recovery/reset initialization and real memory/
timer allocation remain open. The supervisor's RAM enable flag is a fixture
control, not a new USB command available in the app. The existing lossy
fixed-pitch DSP is unchanged.

The supervisor is 534 bytes at simulator address `0x00110000`, with private
32-byte state at `0x20024600`. Three Zig 0.15.2 builds have the same text SHA-256:
`0c20c96e4b689ee1c8c7ab655ab36c06b0f080ef938d1e92269b4290db56de80`.
ELF debug metadata reproducibility is not claimed. No actual free memory is
established by these emulator allocations.

## Original USB reset notification and SDK cleanup

`BusResetUsb` supplies DRES_C and DEV_INT, address-zero transition and the
existing EPSKIP completion model. These register meanings are cross-checked
against the local official LPC54605 header. It runs the original IRQ28,
`0x277DC`, notification dispatcher `0x279D4`, and controller command 14 reset
at `0x27066`. Descriptor and endpoint-table cleanup must come from stock
instructions; the fixture does not write a fake completed application reset.

Five cases cover armed reception, pending PCM, a gated stream, masked delivery
and repeated reset. All clear the original descriptor table and endpoint
callback registrations, discard pending/cancelled PCM, acknowledge reset status
and unwind original IRQs. The repeated case delivers two notifications. Every
case charges observed IRQ instructions at supplied CPI3.

The earlier narrow audio fixture registers stock callback `0x23A24` as its
device notification callback. That is **not a complete application class-reset
context**: it returns status 5 for reset event 1. The original SDK ignores that
status after clearing its endpoint table. The new report records this rejection
in every case. This is a fixture boundary, not proof of a device firmware bug or
successful application recovery. Host enumeration, configuration, console
authentication and reopening a fully initialized audio class are still open.

The next boundary is now mapped from stock initialized data, rather than a
guessed replacement callback. Original setup `0x9400` selects config
`0x200004AC` for nonzero mode byte `0x20001057` (PC), or `0x2000076C` for zero
(Xbox), and calls class initialization `0x25AD4`. That routine registers the
class notification wrapper `0x2597D` through device initialization `0x26AC0`.
The wrapper initializes control endpoints on reset, dispatches class reset
events, then calls the actual config's device callback.

| Stock configuration | Device callback | Initial class records |
| --- | --- | --- |
| PC | `0x29075` | 5 records, including class audio callbacks `0x23A25` |
| Xbox | `0x253C1` | 2 records: `0x25E95` and audio callback `0x28C81` |

[Standalone mapping](validation/20261130-usb-class-map.json) checks the original
initialized-data copy `0x8EBC(0x37200, 0x20000000, 0xA00)` against zero and `A5`
RAM patterns. Both yield identical config/callback records. This is additional
mapping evidence, not a 40th acceptance stage or execution of full class setup.
Next run that real initialization and reset chain, preserving explicit failures
at host configuration and authentication boundaries.

## Reproduce and accepted scope

```powershell
$lab = 'TestResults/firmware-lab'
& tools/firmware/build_audio_lease_replay.ps1 -Zig "$lab/zig/ziglang/zig.exe" -Output "$lab/audio-lease"
python -B tools/firmware/replay_nxp_audio_lease.py "$lab/images/Dev2FW.bin" "$lab/stream-build-a-20261129/audio_haptics_stream.bin" "$lab/stream-build-a-20261129/audio_haptics_stream.elf" "$lab/audio-lease/audio_haptics_lease.bin"
python -O -B tools/firmware/replay_nxp_usb_bus_reset.py "$lab/images/Dev2FW.bin" "$lab/publication-final-20261122/audio_haptics.bin"
```

The suite's new reset stage runs by default (36 stages). Stream binary/ELF add
two stages (38). Adding `--lease-dsp <audio_haptics_lease.bin>` with both stream
inputs adds this supervisor (39). An orphan lease argument is rejected before
file access. Keep the positional legacy DSP and separate stream inputs.

[Validation](validation/20261130-lease-reset.json): **39 contracts, two fresh
normal/optimized stages and 37 audited unchanged report reuses**, not a full
39-stage rerun. Complete fresh parsed reports agree under normal and `-O`.
All eight previous input hashes, runtime/source manifests, transitive imports and
report hashes are recorded or checked; the supervisor is a separate ninth input.
The stock firmware still lacks a verified complete bootloader/recovery path.
Whole-device equivalence, physical safety and a flashable image remain false.

Windows CI for source `7b0b20b` passes 585 desktop contracts, WPF and
the package job: [run 46499363071](https://github.com/skonyd/rw3pronativedshaptics/actions/runs/46499363071). Release is skipped.
