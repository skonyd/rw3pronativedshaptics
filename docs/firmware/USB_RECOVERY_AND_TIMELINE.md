# USB cancellation and independent audio deadlines

2026-11-29, offline stock NXP v2.04.00 and the unchanged Cortex-M4 DSP module.
No device commands, flashing, driver changes or physical output tests were performed.

## Cancellation is not the same as stopping

`replay_nxp_usb_recovery.py` calls original driver cancellation `0x26C60`
for endpoint `0x03`. It executes the stock SDK dispatch, class callback
`0x28670`, application callback `0x28C80` and receive request `0x25348`.
It never clears a guest busy flag or patches a success return.

The cancel callback has event 2 and length `0xFFFFFFFF`. The application
does not copy that sentinel as audio. When its stream gates remain open,
the callback immediately requests another receive: cancellation succeeds
and the class becomes busy again with a genuinely active descriptor.
An explicit extra request correctly returns busy (2), rather than proving
failure to recover. Closing the stream/class/context gate before cancel
leaves the class idle and both descriptors disabled (`0x40000000`). After
restoring the gates, an explicit original request rearms it.

The earlier full-MPS 228-byte completion retains busy without an application
callback. A new request alone returns busy. Calling the original cancellation
then delivers the sentinel and rearms the active stream. The harness initiates
that recovery; autonomous firmware detection of this condition is **not** proven.

Nine scenarios run on both stock and disabled-candidate instances: armed,
short completion, full completion, globally masked pending completion,
pending completion serviced before cancellation, stream off, class off,
context off and four consecutive cancellations. Five invalid post-cancel
descriptor controls reject before any arrival, callback or PCM publication.
Every successful recovery is checked by different new PCM bytes through the
real receive IRQ, not just a return code. The stock/disabled comparisons
include 81,192 bytes of shared RAM, 8192 bytes of USB SRAM and USB state.

The pending race is retained: with interrupts enabled, the completed packet
can be serviced before the cancellation routine runs. With PRIMASK set,
cancellation discards that pending packet, preserves the caller's mask and
acknowledges the old USB interrupt; unmasking does not replay a stale callback.
Neither path erases already queued PCM or proves a motor stop.

This fixture retains the earlier disconnected USB controller state (`DEV_EN`
set, `DCON` clear). Connected EPSKIP handshakes, bus reset, enumeration and
physical disconnect remain outside this cancellation result. The recovery
subclass admits only the additional inactive second-descriptor encoding
actually emitted by stock cancellation; the earlier stricter stage is unchanged.

## Independent USB and DMA deadlines during CPU waits

`nxp_usb_i2s_timeline.py` puts USB arrivals and I2S DMA word transfers on
one instruction-observed timeline. USB slots have their own 96,000-cycle
period and configurable phase. A stereo 32-bit word is read from the original
DMA source every 2000 supplied bus cycles (48 kHz at 96 MHz). All 48 words
are read separately before completion is signaled from the original descriptor
flags. The stock DMA IRQ, I2S callback and three-descriptor reload ring run
without direct host calls to the application RX/TX functions.

The CPU executes original `0x1FF70` waits and the real ISR instructions,
using the existing shared MRT/motor/WWDT fractional phase and an explicit
seven-cycle instruction budget. Deadlines round to the next observed
instruction boundary and must never be delivered early or more than seven
cycles late. The model does not insert host packets on DMA completion.

The scenarios cover early/late USB phase, temporary USB-only IRQ masking,
and a source pause followed by original underrun and re-priming. Six streams
transfer 161 accepted packets (30,912 PCM bytes), 415 DMA blocks and check
7008 exception returns. Early mask-release phase loses four packets; late
phase loses three because rearm has time to complete before the next arrival.
The first assumption of only three losses in both phases was rejected and is
not preserved as a false pass. The pause creates one 20-block silent gap. PCM bytes,
ring cursor/count state, descriptor selection/order and final silence are
checked independently. An unarmed USB descriptor never overwrites its
pending payload. Recorded-capture byte preservation and active Sensa output
remain covered separately by the preceding extended USB stage.

The first attempted strict stock/disabled comparison correctly rejected
equal-time/full-state identity: even disabled hooks execute extra instructions
inside the timed IRQs. The final comparison requires identical PCM, complete
ring contents, cursor/count state and descriptor selection at the same supplied
DMA deadlines. It retains both time traces and the wait-cycle difference;
it does **not** normalize or claim equal all-RAM/timing state. The disabled
hooks add 3080 supplied bus cycles in this pair, not measured silicon latency.

These scenes deliberately stall the foreground publisher. They are not a
new combined autonomous foreground/DSP/Sensa acceptance or an independent
motor-stop proof. Existing full audio/Sensa runs use their separately identified
boundary schedule. Real FIFO occupancy, serial clock edges, bus arbitration,
silicon instruction costs and all CPU work outside the tracked waits remain open.

## Reproduce

```powershell
$env:PYTHONPATH = 'TestResults/firmware-lab/deps'
python -B tools/firmware/replay_nxp_usb_recovery.py `
  TestResults/firmware-lab/images/Dev2FW.bin `
  TestResults/firmware-lab/publication-final-20261122/audio_haptics.bin
python -B tools/firmware/replay_nxp_usb_i2s_time.py `
  TestResults/firmware-lab/images/Dev2FW.bin `
  TestResults/firmware-lab/publication-final-20261122/audio_haptics.bin
# Repeat each with -O; compare complete parsed JSON, including negative outcomes.
```

The suite exposes `nxp-usb-recovery` and `nxp-usb-i2s-time` separately.
The [validation record](validation/20261129-usb-timeline.json) distinguishes
fresh execution from unchanged-report reuse. Stage count is not a device
completion percentage. Whole-device equivalence and flashable readiness remain false.

The [following foreground extension](FOREGROUND_INSTRUCTION_TIME.md) adds
observed main-loop/ISR instruction timing and active DSP/Sensa on these
deadlines, with old poll-time quanta disabled. Next: connected endpoint/reset
recovery, independent elapsed-time motor stop, DSP mailbox coverage and
time-derived ADC readiness.
Bootloader acceptance, verified flash/RAM placement and physical recovery are
still required before a loadable image can be judged safe.
