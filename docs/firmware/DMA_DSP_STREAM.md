# DMA-fed DSP input and USB decode window

Completed 2026-11-30; offline v2.04.00 replay only. No controller firmware was
written. This candidate does not change the desktop app's output backend.

## Why the previous acceptance was insufficient

The independent `replay_nxp_dsp_ingestion.py` observer replays the previously
published stereo scene and checks that the complete scene report is unchanged.
It observes the actual mailbox copies and compiled worker, without changing
guest execution. Of 48 source PCM blocks, the legacy single-slot DSP processes
15 and skips 33 while READY is busy. Its 72 mailbox copies include silence.
Byte-exact headset audio therefore did not establish complete DSP ingestion.
The earlier validation remains valid for its stated PCM/PWM scope, with this
loss now measured explicitly.

A queue-only foreground candidate passed the short scene but failed strict
ingestion on 256 source blocks. Queue capacity alone did not solve throughput.
The final version processes at most one 1 ms PCM block in each configured I²S
DMA callback. Foreground code snapshots the completed four levels and publishes
them; it never competes with the DMA producer over the filter state.

## Separate candidate and memory contract

`build_audio_stream_replay.ps1` builds our versioned stream sources plus the
unchanged fixed-point core. It retains the existing simulator ABI entries but
has separate binary/ELF inputs. The legacy module remains required by earlier
replay contexts. In particular, the queue occupies a region used by an old
direct-callback USB shim: silently replacing that module would invalidate tests.
The suite rejects identical legacy and stream binaries.

| Region | Emulator allocation | Purpose |
| --- | --- | --- |
| Code | `0x00100000`, maximum 8192 bytes | Our linked code, never a verified flash placement |
| Core state | `0x20021000`, 32 bytes | Unchanged fixed-point filter state |
| Snapshot | `0x20021100`, 4 bytes | Foreground levels |
| Metadata | `0x20021400`, 96 bytes | Counters, live levels, generation and interrupt window state |
| Queue | `0x20022000`, 6400 bytes | 32 entries of source address, tick and 192 PCM bytes |

These are simulator allocations, not evidence of available target RAM. The tap
preserves r0–r12, LR and arithmetic flags before resuming original I²S enqueue.
Dirty initialization clears the private regions. Aligned known USB-ring and
three-slot I²S-ring sources are allowed; wrong lengths or pointers are rejected
before reading payload bytes. The queue counts overflow and flushes stale input
before accepting fresh work. The age limit is 250 stock counter ticks, not a
verified 250 ms wall-time guarantee.

The same original two-band DSP algorithm remains lossy. Its two fixed output
pitches are approximately 79 and 190 Hz. Complete input ingestion does not
preserve source phase, arbitrary waveform or simultaneous source pitches.

## USB and DMA must continue while Sensa decodes

Processing every DSP block exposed upstream USB losses: an early mono scene
accepted 46/48 packets. Global PRIMASK around the original Sensa decoder held
audio off too long. Allowing USB alone then failed the I²S FIFO ordering check
because DMA remained blocked. The explicit candidate window allows IRQ28
(USB0) and IRQ1 (configured DMA), with USB INTEN restricted to EP3 OUT bit 6.
Other NVIC sources remain disabled until the original decoder returns. Each
window restores its own entry masks, including the caller's PRIMASK; comparing
to the scene's initial masks would incorrectly reject legitimate stock changes.

The stock USB ISR acknowledges raw INTSTAT before applying INTEN. This would
clear disabled pending endpoint flags during the window. A guarded 10-byte
candidate replacement at `0x277EA` acknowledges only enabled status. The helper
checks the exact original bytes and changes **Unicorn memory only**. It does not
patch a device or emit a modified vendor image. The negative control clears
disabled status bit 2; the candidate retains it, with the same 192 audio bytes.
This does not prove later disabled-endpoint payload dispatch or authentication.

The interrupt window defaults off and is enabled explicitly by the fixture only
after installing the companion ISR patch. A counter rejects unexpected setup;
the accepted scenes require zero window errors. Only the configured I²S DMA13
and RGB22/23 behavior is exercised. Other DMA channels, errors, physical ISR
latency and worst-case execution time remain open.

## Completed acceptance

The five final scenes all retain every USB packet and process every selected
PCM block in order. At each queue commit, a separate Python per-sample integer
oracle checks all 32 core state bytes and all four output levels. Source bytes
are compared before and after processing. Every observed tap runs in DMA IRQ1.

| Scene | Source blocks | PCM bytes | Queue peak | Lost / overflow |
| --- | --- | --- | --- | --- |
| Silent | 48 | 9216 | 1 | 0 / 0 |
| Stereo mixed tones | 48 | 9216 | 1 | 0 / 0 |
| Left mixed tones | 48 | 9216 | 1 | 0 / 0 |
| Right mixed tones | 48 | 9216 | 1 | 0 / 0 |
| Sustained stereo | 256 | 49152 | 1 | 0 / 0 |

Totals: **448 blocks / 86,016 PCM bytes**, 379 foreground iterations/windows,
10,047 checked IRQ returns, 3392 PWM samples and 17 decoded Sensa frames.
Stereo activation, opposite-channel/trigger isolation and final quiet drain
pass against the idle reference. GPIO release uses a shared supplied cycle
deadline. Maximum observed tap-to-original-enqueue cost is 36,953 supplied
bus cycles, below the fixture's 96,000-cycle period. CPI7 and 96 MHz are supplied
model parameters, not measured hardware timing. The long scene executes the
original full ADC startup before periodic ADC-B work; no healthy flag is forged.

Additional controls cover full capacity/drop-new/no-overwrite, sequence wrap,
64-block DSP math, stale ages 249/250 at tick wrap, disable/re-enable with both
caller masks, invalid input, boot clearing, original game packet priority and
fresh-only rearm. Busy stock decoding explicitly defers stop.

A supplied test IRQ faults input while a strong frame is being encoded. The
cached strong snapshot deliberately survives until commit. The generation
guard then publishes silence. Bypassing just that branch in emulator memory
reproduces stale nonzero output and is rejected by the same acceptance check.
This demonstrates an effective test, not a physical motor watchdog.

## Connected skip handshake

`nxp_usb_skip.py` models the original EP3 EPSKIP branch after the stock controller
requests DCON. DCON is a software connect request, not proof of a physical host
connection. Sixteen cases combine supplied completion delays 0/21/9000/48000
bus cycles, active/gated streams and caller PRIMASK 0/1. Original cancellation,
sentinel callback, rearm and subsequent IRQ reception preserve 192 fresh PCM
bytes in each case. With no completion, the original polling loop remains
pending until the replay's 200,000-instruction bound fails. The test does not
invent acknowledgement or claim a new firmware timeout. Bus reset,
enumeration, authentication and recovery from a broken application remain open.

## Reproduce and provenance

```powershell
$lab = 'TestResults/firmware-lab'
& tools/firmware/build_audio_stream_replay.ps1 -Zig "$lab/zig/ziglang/zig.exe" -Output "$lab/audio-stream"
python -B tools/firmware/replay_nxp_dsp_stream.py "$lab/images/Dev2FW.bin" "$lab/audio-stream/audio_haptics_stream.bin" "$lab/audio-stream/audio_haptics_stream.elf"
python -O -B tools/firmware/replay_nxp_stream_faults.py "$lab/images/Dev2FW.bin" "$lab/audio-stream/audio_haptics_stream.bin" "$lab/audio-stream/audio_haptics_stream.elf"
python -B tools/firmware/run_simulator_suite.py "$lab/images" "$lab/publication-final-20261122/audio_haptics.bin" "$lab/wired.pcap" "$lab/dongle.pcap" --active-stereo-excerpt 3000 --stream-dsp "$lab/audio-stream/audio_haptics_stream.bin" --stream-elf "$lab/audio-stream/audio_haptics_stream.elf"
```

Use Unicorn 2.1.4, Capstone 5.0.7, Python 3.13.5 and Zig 0.15.2 for the pinned
result. The final binary is 7308 bytes; three builds have SHA-256
`a97bd0cd0bdf52efb543b891440e2d7f59473e78490f697dc4ac8cc72617ecdc`.
ELF text and symbol maps agree; ELF debug paths differ, so ELF reproducibility
is not claimed.

[Public validation](validation/20261130-dsp-stream.json) records **37 contracts:
four fresh stages run normally and with `-O`, plus 33 audited unchanged report
reuses**. Full parsed normal/optimized reports agree for all four fresh stages.
The six old input hashes, runtime, transitive imports and reused report hashes
were rechecked. The optional stream binary/ELF hashes are separate. Small child
process controls also check optimization levels 0/1/2 and `-B`; they are not a
claim that the complete firmware suite ran under `-OO`.

Next: an independent elapsed-time output stop under blocked foreground work,
USB reset and endpoint restoration, further DMA/peripheral faults, runtime
commands, and verified real memory placement. Missing bootloader acceptance,
safe readback/recovery and physical timing prevent a flashable readiness claim.

Windows CI for source `6f73fed` passes 585 desktop contracts, WPF and
the package job: [run 46494926717](https://github.com/skonyd/rw3pronativedshaptics/actions/runs/46494926717). Release is skipped.

Later continuation: [foreground lease and USB reset](FOREGROUND_LEASE_AND_USB_RESET.md)
narrows the stalled-foreground stop gap with a separate compiled supervisor.
Masked interrupts and an occupied decoder remain explicit limits. Original
USB reset clears SDK state but does not prove complete application recovery.
The [39-contract record](validation/20261130-lease-reset.json) retains this
stream milestone unchanged and adds two fresh normal/-O stages.
