# Continuous foreground instruction timing

2026-11-29. This extends the [USB/word-deadline replay](USB_RECOVERY_AND_TIMELINE.md).
It runs locally extracted stock NXP v2.04.00 instructions and the unchanged
6206-byte replay DSP. No physical device output or firmware write is involved.

## What changed

The earlier independent-deadline scenes advanced time only inside two tracked
wait helpers and their interrupts; they intentionally stalled the foreground
Sensa publisher. `ForegroundInstructionClock` now charges the observed
foreground and handler instructions **outside** those helpers too. It shares
their fractional bus/WDCLK phase and excludes IRQ/FP instruction restarts.
Existing wait clocks retain ownership while active, so an instruction cannot
be charged to both. Core-clock transitions are rejected during this fixture.

The old FLEXCOMM2/3 fixtures added a supplied 125us quantum on each selected
poll. Both are disabled here. The clock checks total elapsed MRT/WWDT time
against the sum of all three instruction owners, checks fractional conservation
and requires zero injected poll quanta. The early exploratory prototype still
had those older clocks enabled; its successful output alone was insufficient
for this new timing claim and is not the final validation.

USB slots and 48k stereo DMA words retain their own deadlines, independent
of main-loop boundaries. The main loop, class callback, I2S callback, DSP,
Sensa encoder, original decoder, timer handlers and SCT duty updates execute
under the same supplied seven-cycle instruction budget. PWM is sampled at
440 separate 24,000-cycle deadlines, rather than after each host iteration.

The original SPI completion adapter previously required exactly one serviced
IRQ. A running instruction clock can legitimately raise timer/USB IRQs during
the same batch. The new subclass instead requires the particular SPI driver's
callback exactly once and an acknowledged DMA source. It retains paired RX/TX
completion, original callback/receive-buffer checks and rejects duplicate or
unshifted completion. Older stages and their contracts are unchanged.

The former 100-instruction, four-byte loop-header slice rejected a pending
IRQ in the left-only scenario. The new adapter retains one finite, at most
one-million-instruction budget across both header and body, preserves the
stack/boundary and checks both wait-clock owners returned. No ISR is skipped.
The initial normal/optimized rejection is retained as a harness boundary,
not a firmware or physical-controller defect.

The suite runner now propagates its Python optimization mode to children.
A separate real child-process regression checks modes 0/1/2 and `-B`; this
is not a claim that the whole firmware suite was freshly rerun with `-OO`.
The firmware stage itself is compared under normal Python and `-O`.

## Acceptance and scope

Six scenes cover stock, disabled candidate, active silent PCM, stereo, left-only
and right-only audio. Each source has 48 packets. Full normal/optimized reports
match: 55,296 PCM bytes, 2484 foreground iterations, 9678 checked exception
returns and 2640 PWM observations. The three active scenes independently check
15 decoded frames, including one stop per scene. Checks require complete
accepted PCM preservation, ring drain, original three-descriptor reloads,
no pending USB/DMA source or exception frame, exact foreground dispatch count
and final silent FIFO blocks. Active cases also require independently decoded
compiled Sensa frames, a silence publication and released audio ownership.

Stock/disabled PCM rings and PWM traces must match. Active stereo and mono
traces are checked against the silent-PCM reference at the same supplied PWM
deadlines: the intended palm must change, the opposite palm in a mono scene
must remain at reference, both triggers stay idle and the final eight samples
return to reference. Time traces and instruction counts are retained rather
than claiming equal execution time for extra candidate code. The older GPIO
release fixture still changes P3_17 at foreground iteration70, so the pair
does not supply identical wall-clock GPIO timing or prove full-state equivalence;
its claims are deliberately limited to PCM rings and idle PWM. Schedule that
input on a shared deadline before making broader timing comparisons.

This is broader execution coverage within a configured steady-state fixture,
**not** exact LPC cycle timing or a whole-device emulator. It does not charge
physical exception stacking, flash/bus stalls or unexecuted branches. ADC
readiness and I2C peers remain supplied models; SPI bytes are transferred by
their separately identified fixture, not a retimed serial-bus simulation.
USB setup/authentication, full boot, RF acquisition/clock behavior and physical
motor response remain open. A source-drain silence frame is not an independent
elapsed-time motor-stop proof under a blocked foreground/masked interrupt.

The module still uses simulator-only code/RAM addresses. The single-slot DSP
mailbox can skip a producer while ready; source PCM
equality on the headset path is not a proof of complete DSP input coverage or
waveform fidelity. Its ingestion/overload accounting remains a separate task.
Runtime selectors are fixture memory controls, not a new controller USB
command. No loadable firmware
or safe flash/RAM placement follows from successful replay. Resident bootloader
acceptance and verified recovery are still absent.

```powershell
$env:PYTHONPATH = 'TestResults/firmware-lab/deps'
python -B tools/firmware/replay_nxp_foreground_time.py `
  TestResults/firmware-lab/images/Dev2FW.bin `
  TestResults/firmware-lab/publication-final-20261122/audio_haptics.bin
# Repeat with -O and compare the entire parsed result.
```

Suite stage: `nxp-foreground-time`. See the
[validation record](validation/20261129-foreground-time.json) for source/input
hashes, full result and the distinction between fresh runs and audited reuse.
