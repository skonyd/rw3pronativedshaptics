# Open research questions

Each entry has a next concrete step and lists what is already ruled out. Close an entry by moving its outcome
to [EXPERIMENTS.md](EXPERIMENTS.md).

## Firmware audio-to-haptics

- E-20261206-01: the final image preflight exercises stock regressions
  for reset RAM, settings and interrupted EEPROM writes, audio DMA,
  palm/trigger PWM, RGB SPI and watchdog. Next apply it to the first
  linked application candidate, exercise the candidate feature enabled,
  and establish board placement, package acceptance and recovery after
  application failure. The wired EP3 fixture and physical Xbox acceptance
  remain open.

- E-20261205-10: the final-image validator has an optional wireless Xbox
  comparison against stock Dev2, with both stock radio images pinned.
  The dongle endpoint comparison uses a Windows capture and the RF
  fixture supplies established link state. Next use the same
  [wireless acceptance checks](../firmware/README.md#real-xbox-acceptance)
  on stock and an approved candidate on a real console. Cold start,
  reconnection, input, headset audio and game rumble remain unverified
  for an installed candidate.

- E-20261205-09: the compact DSP text is 2664 bytes. The largest stock
  fill run is 734 bytes, so contiguous stock-fill placement is unavailable.
  The private simulator regions are outside the stock scatter ranges.
  Runtime stack, DMA use and board RAM ownership still require proof.
  The supervisor remains fixed-address code. Next establish verified
  placement and link the supervisor and dormant runtime controls against it.

- E-20261205-07/08: the final-image validator accepts the captured Dev2
  v2.04.00 application format and detects layout, startup and USB faults.
  Run it on the actual linked candidate with a reviewed change manifest
  when that file exists. No candidate tied to a physical recovery test
  has been supplied. The local Razer updater signature and stock
  application are verified. The observed device is the receiver and
  there is no observed `1532:110E` instance. Independent entry and stock
  restore after application failure remain blocked pending board-specific
  evidence. See the [recovery plan](CUSTOM_FIRMWARE_PLAN.md#recovery-evidence).

- E-20261205-02: the new Xbox class stage matches device/configuration
  descriptor responses and dispatches captured 0x05/0x09 messages after
  both resets. The exercised stock 0x09 path tests an unset audio-class
  flag. The capture and class-startup slice do not establish EP3 readiness.
  Next obtain a complete cold-start-to-audio trace and follow the original
  setup steps that establish readiness. Then verify new PCM across reset
  without writing application-ready flags from the harness. The strict
  suite gate reports `blocked_at_ep3` on the present input.
- E-20261205-03: under the configured-audio fixture, the coupled USB/DMA/DSP
  reset preserves the same 44-block prefix in running and stalled foreground
  cases. The lease stops the stalled publication when its IRQ remains
  deliverable. This narrows the active reset gap. Repeat the same assertions
  from a fully established class session when the wiring between enumeration
  and audio readiness is modeled.
- E-20261205-04/05: the isolated PC class call initially reached a null
  driver slot. The reserved fifth class has a null descriptor, so the
  stock scan reads the type byte from ROM address 4. Supplying two
  nonmatching ROM values lets original PC class setup and the 327-byte
  control transfer complete twice. Nine bytes still differ from the
  trace (EP0 maximum packet size, endpoint numbers and XUSB aliases).
  Next trace the board-time endpoint-selection and EP0 size logic, then
  compare against the capture without supplying the final layout.

- E-20261130-190..193: the separate compiled MRT channel-1 supervisor now
  stops foreground-stalled audio under a deliverable IRQ. Nine behavioral
  conditions, four installation guards and one CPI7 instruction-timed stall
  pass normal/-O. This narrows the independent-stop gap; PRIMASK/BASEPRI/NVIC
  blockage prevents it, and an occupied decoder explicitly defers until its
  consumer IRQs resume. Real timer availability, physical stop, a production
  timeout and reset initialization remain open. Five USB reset IRQ cases now
  run original SDK cleanup, but the narrow audio callback returns5; full
  application reset/reconfiguration, enumeration and authentication are not
  established. E-20261130-195 maps actual class wrapper2597D and PC/Xbox
  device callbacks29075/253C1 through original initialized config tables.
  Next execute their actual initialization/reset chain and prove new audio
  reception without host-written healthy state; the mapping alone is not
  complete class setup or another acceptance stage.
  See [scope and commands](../firmware/FOREGROUND_LEASE_AND_USB_RESET.md) and
  [39-contract record](../firmware/validation/20261130-lease-reset.json):
  two fresh stages and 37 audited reuses. No controller write occurred.

- E-20261129-180 and E-20261130-180..183: legacy input loss is now measured
  (15/48 processed); the separate DMA-fed candidate processes 448/448 selected
  blocks with a full fixed-point state/level oracle. Normal/-O reports agree.
  Queue-only long input failed; configured DMA processing plus the USB/DMA
  decode window fixes these observed cases. A fault during encoding cannot
  replay stale nonzero output; its guard-bypass negative is rejected. Sixteen
  supplied DCON/EPSKIP cancellations recover new PCM, but missing completion
  still hangs until the emulator instruction bound. See
  [DMA stream scope](../firmware/DMA_DSP_STREAM.md) and the
  [37-contract validation](../firmware/validation/20261130-dsp-stream.json):
  four fresh, 33 audited reuse. Next implement/test an independent elapsed-time
  output stop under foreground blockage; model bus reset and endpoint
  restoration, unexpected DMA sources/errors and runtime control commands.
  Retained disabled USB flags are not proof of endpoint dispatch/authentication.
  No real memory allocation, bootloader acceptance or safe recovery is proven.
  The algorithm remains fixed-pitch/lossy. This candidate is not used by the app.

- E-20261114-22 verifies stock palm oscillator pitch in samples. For the
  Bluetooth DSX music reference, compare muted-speaker and haptics-off
  controls using the same synthetic source. Measure Wolverine output
  bandwidth before choosing a PCM-to-duty playback band.

- E-20261114-04 establishes wired and dongle GIP audio at the host USB boundary
  and locates the NXP ring copy. E-20261114-06 exercises queue priming and
  underrun with scheduled callbacks. Trace hardware interrupt delivery and
  timing. E-20261115-91 checks both B91 startup relocation layouts and
  matches the dongle Xbox descriptor to the captured host endpoints.
  E-20261115-92 verifies the stock dongle endpoint dispatcher and
  1024-word PCM ring with every captured slot and exercises the
  downstream stereo split. E-20261115-93 runs the event helper at
  0x5310 and the ring consumer from 0x5664 for seeded requests and
  clock values. E-20261115-94 executes the stock context initializer
  and returns resampled PCM to the ring consumer's caller. E-20261115-95
  verifies stock PCM ring reset with dirty buffers. Next identify
  that caller and its scheduling source, follow the processed output
  to a verified RF packet. E-20261115-96 executes the controller
  Telink's stock I²S setup and PCM writer from 0x12B44. E-20261115-97
  adds the stereo resampler at 0x20022374 to that replay. E-20261115-98
  runs the board setup and 0x2002656C decoder with 240 samples per
  channel. Its return value is insufficient to verify audio.
  E-20261115-99 verifies the stock 0x26D58 encoder and pairs its
  35-byte outputs with the controller's decoder. E-20261115-100
  connects the stock USB endpoint to service 0x5958 in two capture
  windows. Stock writes the worker cursor and the timer handler
  reaches it using a modeled pending bit. E-20261115-101 runs the
  controller's stock 128-byte receive copy and dispatcher with
  prepared queue slots. A slot's bit 2 selects loss on both
  lanes. E-20261115-102 follows those encoded bytes through the
  stock TX DMA pointer and into the controller's queue with the
  stock RX IRQ. It rejects absent IRQ, CRC error, oversize, and
  immediate duplicates. E-20261115-103 follows the stock playout
  branch to stereo interleaving, resampling, ring write and slot
  clear under a fixture ready state. E-20261115-104 verifies the
  stock Timer0 vector, autonomous slot choice, modeled compare-driven
  pacing, cold mute and loss/recovery. E-20261115-105 runs stock
  system-timer counter publication and catch-up from a single
  synchronized seed. It also tests the RF timestamp gate. Next
  model the full system-timer event cadence and sync acquisition.
  E-20261115-106 verifies a stock retry and matching response with
  the next slot sent after stock releases the previous one. Extend
  it to the full TX schedule and retry budget. E-20261115-107
  connects controller PSPI to the stock NXP FLEXCOMM5 (DMA 10/11)
  and verifies the reply in the stock Telink parser. E-20261115-108
  reads the stock I²S clock configuration on both MCUs and runs the
  Telink mono receive reader through a modeled DMA wrap. Resolve the
  pin routing and mode-dependent clock ownership before connecting
  the PCM paths. E-20261115-112 follows the Telink mono block through
  the stock encoder, controller RF DMA and dongle IRQ to the
  stock voice queue. E-20261121-02 follows the separate audio slots
  through stock decode, mono resampling, ring wrap and the USB 0x87
  producer with underrun and loss/recovery. The stock audio-timer
  handler and USB dispatcher also invoke those workers under
  modeled pending bits. Next derive their invocation times and RF
  acquisition from the full stock scheduling flow. E-20261121-03 validates
  all 6,272 captured USB IN packets, their eight-packet host grouping and
  the nonzero sequence wrap. Derive actual host polling/interrupt pacing;
  the background-level captured microphone data cannot validate the
  synthetic uplink waveform.
- E-20261115-109 exercises six NXP ADC channels and reaches the stock
  GIP input queue with two analog trigger fields. E-20261115-111
  reaches the stock USB0 descriptor and completion on endpoint 0x81.
  Next verify stick calibration, GPIO/PINT edges and reports with
  independently observed physical controller input and USB timing.
- Model FIFO pacing and independently validate interrupt timing.
  E-20261114-12 covers grouped USB arrivals with 0–48 fixture ticks of
  midstream pause, including silence and PCM recovery.
  E-20261114-11 covers continuous reload under a fixed fixture schedule.
  E-20261114-10 covers
  the first reload and checks the same PCM against the original DSP.
  E-20261114-09 executes the
  initial descriptor generated by stock I2S setup. E-20261114-08 covers the stock
  I2S completion callback through the next DMA submission using injected
  descriptor counts and IRQ events. Compare with an
  independent timing trace, including recovery at different ring positions. SCT register
  writes are covered for seeded duty and synthesized palm transients
  (E-20261114-13). E-20261114-14 covers continuous palm bands with fixture
  gain tables. E-20261114-15 covers the stock initializer with controlled
  profile knots. E-20261114-16 covers RAM profile conversion and interpolation.
  E-20261114-17 covers calibration EEPROM loading and factory fallback.
  E-20261114-18 covers user profile reads and fallback. E-20261114-19
  covers deferred page attempts and interruption snapshots. E-20261114-20
  corrects the emulator completion hook and verifies save and reload.
  E-20261114-21 covers Xbox trigger SCT output and transient cutoff.
  E-20261114-26 uses stock SCT initialization in the PWM replays.
  E-20261114-28 follows the later clock switch to a 1 ms refill, exercises
  the stock 16-slot startup and underrun duty hold, and supersedes the
  intermediate 8 ms result from E-20261114-27.
  E-20261114-29 tests an ARM trampoline at TX 0x2315C in the scheduled
  stock/candidate trace, with a compiled worker and forced mailbox
  interleaving. E-20261114-32 exercises the worker at stock foreground
  call site 0x2F5FA with priority for a pending game frame. Next establish
  whole-loop cadence, safe memory placement, race-free frame publication
  and worst-case preemption.
  E-20261114-33 covers the application reset vector and stock/candidate
  startup comparison through five modeled MRT-driven peripheral timeouts.
  E-20261115-90 completes the first NXP I²C read through six simulated
  FLEXCOMM3 events. E-20261121-06 models that register peer from stock
  commands through all nine configuration writes and reaches the first
  four-byte read on FLEXCOMM8 (IRQ40, address 0x20/register 0x82). It
  tests identity boundaries, NACK, missing/delayed IRQs and timeout/retry
  with stock/candidate state comparison. The four-byte replies are
  synthetic, not captured device status. Identify the actual second
  peer and its response protocol before continuing its status parser.
  E-20261121-08 adds modeled MSP/PSP basic exception entry/return,
  pending/active aliases, mask checks, priority grouping and preemption.
  It keeps the original direct-call regression separate. E-20261122-03
  adds bounded eager/lazy FP frames and the stock CTIMER2/3 Sensa vectors.
  It also corrects Unicorn's forced M33 selection in the shared NXP
  Replay and core fixtures; the selected CPU is now asserted as M4.
  Original timer duty/depth and stock RAM match the direct-call baseline
  in six cases, with 792 balanced entries/returns and full FP register
  preservation checks. E-20261122-06 adds actual DMA0/I²S/TX execution
  and nested CTIMER3/CTIMER2 delivery during the compiled DSP worker.
  The new checker compares suspended registers without restoring a
  host CPU context, and deliberately corrupted stack words are rejected.
  E-20261122-20 moves candidate Xbox packing/publication into compiled
  ARM code, with an accepted-class-16 notice, protected copy/decode and
  a game-owner latch. Older host-built paths remain references.
  E-20261122-30 now advances the source counter only through original
  MRT IRQ9 stores: every eight delivered interrupts under the initialized
  12,000-clock MRT interval. The common 96 MHz virtual schedule includes
  CTIMER2/3 and DMA blocks, but CPU instruction time and full main-loop
  scheduling remain supplied/unclosed. A 2 ms masked-copy input coalesces
  fifteen MRT events and reaches counter 250 at 252 ms virtual time;
  never conceal that loss with host counter catch-up. Next investigate
  an independent elapsed-time safety source, close other foreground
  tasks and measure masked worst-case time. A busy decoder can delay
  the foreground stop separately. See [clock limits](../firmware/STOCK_CLOCK_REPLAY.md).
  E-20261122-40 follows the original loop header, watchdog setup/feed
  and IRQ0. A specialized fixture supplies WDTOSCCTRL reset 0x140,
  giving nominal 800 kHz and stock TC 400000. Blocked-delivery cases
  request reset without falsely executing recovery. But the original
  warning ISR feeds WWDT itself: explicitly enabling IRQ0 lets it
  prevent reset while foreground/audio ownership stays stalled. Determine
  the actual board IRQ0 enable/priority path before relying on WWDT for
  foreground safety. Close the changed-tick tasks/background USB branch,
  oscillator power/reset inheritance and APB/WDCLK synchronization.
  A watchdog reset request is not a verified bootloader/actuator stop.
  See [watchdog limits](../firmware/WATCHDOG_AND_LOOP_GATE.md).
  E-20261122-60 now executes complete original foreground iterations
  with explicit GPIO byte inputs and raw fields 0x200019C0/0x2000A538
  both set to one. The loop itself reaches Sensa dispatch; the host no
  longer calls that dispatcher directly in this path. Raw scanning
  covers 29 pins/63 scenes; physical button names and debounce/report
  mapping remain open. E-20261122-70 integrates the existing I2C peer
  through original callback registration and the real IRQ17 vector. The
  (1,0) raw-gate fixture now completes, with original identity retries
  and timeout cleanup; two (0,*) cases stop later at PC 0x20672 reading
  FLEXCOMM9 SPI FIFOCFG address 0x4009AE00. E-20261123-90 now follows
  the original RGB serializer and SPI9 DMA 22/23, separately from the
  FLEXCOMM5 radio control replay. Global DMA initialization/reset and
  I2S reconstruction precede it. The selected low-GPIO fixtures support
  this path and active audio in (1,0); the raw flags/pin meanings remain
  unverified. E-20261123-100 adds an explicit P1_8 byte latch and runs
  the original D620 busy wait with a supplied CPI budget; argument 200
  is not proof of 200ms. Both falling-input variants now stop after 89
  iterations at 0x10BB6 / 0x40088800 (FLEXCOMM2 I2C), before the low latch
  write. Its caller targets slave 0x1A; peer identity is unknown. Next
  read the later [release extension](../firmware/I2C_RELEASE_REPLAY.md):
  E-20261127-100/101 executes original Initialize/PowerControl, IRQ16 and
  five exact writes through GPIO low in an explicit ACK fixture. Fifteen
  protocol/register and three blocked controls reject; direct fault
  cases retain original retry behavior and callback distinction. The
  physical chip remains unknown; longer all-ACK cycles also reach ADC B
  after 199/255 iterations, so NACK is not required for that boundary.
  Full-audio NACK instead stops later at
  0x9FB2/0x400A000C after GPIO low. Next follow that peripheral/error
  branch (ADC0 sequence B; existing ADC model is sequence A only),
  actual concurrent USB/DMA arrivals during stalls and independent
  elapsed-time stop. Do not infer full board power-down or recovery.
  E-20261128-100/101 now integrates the original ADC-B setter/enable,
  reader and average with explicit 12-bit/readiness fixtures. Both former
  boundaries return, including a 575-iteration stereo run. Nineteen
  invalid cases reject; seven read cases and independent 4096-input /
  468-mean checks pass. No board voltage/ADC timing is measured. Missing
  readiness retains the old result, exhausts eight polls, and stops at
  the original power-control write 0xA034/0x40000620 in that stage.
  E-20261128-110/111 executes that fallback and full original 0x90E0
  calibration/pin/clock setup with count-supplied completion. Six startup,
  two full recovery and four averaging-fault scenes plus 15 guards pass
  with identical normal/optimized reports. Original setup enables sequences
  even after four failed calibration attempts; the original average uses
  stale data and can mark ready after all ten conversions fail. These are
  future candidate error-propagation requirements, not hardware fixes.
  E-20261128-120/121 now combines six-channel A scans and B reads with
  the original full setup/recovery lifecycle. Twelve foreground and eighteen
  startup scans, all six warm fault positions, interleaved B recovery and
  original RAM-queued trigger press/release reports pass. Twenty guards
  reject unsupported inputs/registers/overlaps. Full foreground stereo/L/R
  and A-/B-timeout audio runs preserve PCM and check isolated/drained PWM;
  stock/disabled state matches. Normal/optimized reports are identical.
  Power-down aborts pending channels: original failed reads can store
  retained raw values without inversion; future candidate needs freshness
  status. No physical defect, host delivery or authentication is established.
  The former 0x1982C boundary remains only in the older stage's own contract.
  E-20261128-130/131 now advances supplied MRT/motor/WWDT time inside
  original 0x1FF70, its division helpers and IRQs. Nine profiles and CPI1/3/7
  preserve original loop work. Shared D620/1FF70 fractional phase fixes a
  discriminating 77-versus-78 WDCLK boundary. Four DMA completion scenes
  run original handlers, including nested DMA-over-MRT; four full ADC setups
  and timed stock/disabled/stereo-recovery streams pass normal/optimized
  equality. Fifteen guards plus terminal WWDT expiry pass. Masked 34/33
  MRT expiration/coalescence retains lost time; independent stop is not done.
  E-20261128-140 runs the original USB0 OUT descriptor, IRQ28 and PCM
  callback on captured wired slots during the original wait with supplied
  deadlines. Wrap, masked completion, rearm and short packet recovery pass.
  E-20261128-150/151 extends this with strict USB register/descriptor
  guards, five timed scenes and seven ring states. Received-byte stats can
  increase without ring admission; full-MPS228 can stay busy without an
  application callback/rearm. Length198 alone does not validate a header.
  Sixty-four captured packets preserve 12,288 PCM bytes through USB IRQ
  and original I2S selection. Stock/disabled plus DMA/Sensa stereo checks
  pass; combined streams still schedule USB at I2S boundaries. Both new
  USB stages match normal/-O; the base result is reconciled unchanged.
  See [Extended USB scope](../firmware/USB_ARRIVAL_REPLAY.md).
  E-20261129-160/161 executes original cancellation/class/rearm without host
  busy-flag patches: active stream cancellation rearms; gated stop stays idle;
  full-MPS recovery needs an explicit harness cancel. Five invalid descriptor
  controls reject. Six independent USB/48k word-paced DMA streams during
  original waits/IRQs preserve accepted PCM, expose mask-release losses and
  cover pause/repriming. The stock/disabled comparison retains CPU overhead
  instead of claiming all-RAM/timing identity. Normal/-O reports match.
  See [cancel/timing scope](../firmware/USB_RECOVERY_AND_TIMELINE.md).
  E-20261129-170/171 now adds continuous observed foreground/IRQ instruction
  timing and active DSP/Sensa on that independent timeline. Old I2C poll
  quanta are disabled; shared fractional/whole-interval conservation prevents
  hidden time additions. Six stock/disabled/silent/stereo/L/R scenes compare
  PCM rings and independently sampled PWM, isolation and final drain. This is
  supplied CPI7, not physical/all-path timing or full boot. Headset PCM equality
  does not prove every source block passed the single-slot DSP mailbox.
  See [foreground timing](../firmware/FOREGROUND_INSTRUCTION_TIME.md).
  Later stream/EPSKIP stages narrow the input-loss and connected-cancel gap.
  Next cover bus reset, independent elapsed-time motor stop, other DMA faults,
  unexecuted paths, derive
  ADC readiness from time, cover more CPU work and validate independent
  elapsed-time output stop. Physical cycles/latency and simultaneous A/B priority,
  external triggers/bursts and ADC conversion IRQ/DMA remain unverified.
  See [USB0 OUT scope](../firmware/USB_AUDIO_OUT_REPLAY.md).
  See [Calibration-time scope](../firmware/CALIBRATION_TIME_REPLAY.md).
  See [Unified ADC scope](../firmware/ADC_DUAL_SEQUENCE_REPLAY.md). Calibration retention and overlapping dummy/calibration
  requests need physical evidence; completion fixtures do not prove timing.
  See [ADC recovery scope](../firmware/ADC_RECOVERY_REPLAY.md).
  Keep all original GPIO events; reassertions are not physical motor proof.
  See [ADC-B limits](../firmware/ADC_B_FOREGROUND_REPLAY.md).

  SPI DMA error flags also expose a delivery-evidence gap: original driver
  callbacks receive transfer-done=0 but still publish application status 0
  and ready with no FIFO clocks. Future custom firmware must preserve
  errors and define abort/retry; do not accept ready alone as delivery.
  E-20261123-91 passes all 22 stages, with unchanged prior 21 reports
  and full normal/optimized RGB equality. Five active audio cases
  cover 41 shared IRQ batches and 45 independent frame checks, but
  the falling-GPIO I2C and real timing/error-safety limits above remain open.
  E-20261123-101 covers 23 stages (four fresh, nineteen audited unchanged
  report reuses), with affected prior reports and full normal/optimized new
  output identical. Six audio/filter scenes drain safely in their fixtures.
  The new instruction clock is limited to D620 and its IRQs; supplied CPI
  is not physical timing or a complete event scheduler.
  E-20261127-101 extends that selected release path, while the
  full-audio NACK/MMIO boundary and physical/timing limits remain open.
  The I2C wait schedule supplies 125us logical quanta, not CPU cycle timing.
  E-20261122-71 passes all 21 stages, with prior 20 reports unchanged
  and normal/optimized I2C equality; the saved run records validated
  recovery after a tool interruption. This does not close the limits above.
  The selected loop fixture still uses boundary-supplied USB receive calls/clock events and does
  not close continuous CPU timing or actual board IRQ0 configuration.
  See [foreground limits](../firmware/FOREGROUND_LOOP_REPLAY.md).
  Add/verify real control commands and arbitrate separate normal GIP
  rumble/trigger feedback, which is outside the class-16 ownership latch.
  Stock reads write-only
  DMA INTENCLR at 0x12AA4/0x12FB4. Its real readback is unknown; 0,
  0x80 and 0xFFFFFFFF are explicit fixture inputs, not hardware facts.
  Resolve that readback and consequences for the other DMA channels.
  Modeled setup yields INTENSET 0x6000 for readbacks 0/0x80 but 0x2000
  for 0xFFFFFFFF, removing channel 14's enable. Do not interpret a TX
  pass under all three fixtures as proof of the complete audio path.
  General FPU-control manipulation,
  system exceptions/fault escalation, peripheral event clocks, late
  arrival and cycle-accurate tail chaining remain open. Validate actual
  timing independently; basic-frame replay is not full NVIC fidelity.
  Independently validate timing and pin-level PWM. The runtime switch
  remains a simulator input.
- Identify board debug pads and obtain a read-only stock backup if supported.
  Verify a spare-unit restore before any hardware candidate. Bootloader
  behavior remains unknown with only the update package. E-20261121-04
  corrects earlier statements that implied bootloader acceptance or
  power-cycle recovery was proved; G0 remains partial.

## Q1. Palms + trigger motors together (Xbox-mode 4-zone stream)

- **Why:** the firmware has a 4-body-part Sensa descriptor (palms + 249/149, probably the triggers), used only
  in Xbox mode.
- **Ruled out:**
  - PC-mode trigger motors through XInput, WGI or GameInput (E-20261108-03, E-20261110-09).
  - Razer HID in Xbox mode (E-20261110-02).
  - GIP headset audio (E-20261110-03).
  - A GameInput haptic endpoint, as shipped (E-20261110-12).
  - Firmware flashing (safety rule).
- **Done (2026-11-10):**
  - A third-party app gets the GIP provider.
  - Razer packets tunnel in GIP 0x0F/0x10, and our app can send them.
  - Sensa class 0x16 answers in Xbox mode and serves the 4-body-part descriptor (E-20261110-13..16).
- **Answered 2026-11-11:** yes. One Xbox-mode Sensa frame drives the palms (216/116) and the trigger motors (249/149)
  (E-20261111-03/04).
- **Built into the app 2026-11-11** (977b181, 1125bd5): haptic PCM → palms, trigger effects → 249/149, ≥ 11 ms
  per frame, silence on stop. **Remaining:** feel it in a real DualSense game.
- **Details:** [XBOX_MODE_HAPTICS_ROUTE.md](XBOX_MODE_HAPTICS_ROUTE.md)

## Q2. Bit layout of the 4-body-part Sensa frame (closed 2026-11-11)

- **Answer:** solved by emulating the firmware decoder (E-20261111-01). Layout in
  [SENSA_USB_PROTOCOL.md](../SENSA_USB_PROTOCOL.md), section "Xbox mode frame".
- **Still open:** how the raw pitch field of 249/149 changes the trigger motors. Strength clearly raises level and
  speed. Measure with the mic held close.

## Q3. Hum suppression hurts hits at low volume (-12 dB)

- **Known:** E-20261110-00. The user said "leave it for now".
- **Next step:** none planned.

## Q4. First hit after silence is ~4.5 dB weaker with transient records

- **Known:** E-20261110-01.
- **New 2026-11-11 (E-20261111-02):**
  - The old record layout shifted the right hand when the left hand had a hit. That bug is fixed, which may
    change this result.
  - The `101` "tail" is explained: it was the right hand's first bits.
- **Next step:** repeat the mic A/B for transient records with the fixed encoder.

## Published desktop package (historical failures; resolved 2026-11-27)

Later app commits resolve the build blocker: main 5ff0450 / CI 45876635460
passes 585 contracts, WPF and the package job. The release job is skipped.
The old source-specific failure notes below remain history; these results
do not establish whole-device firmware equivalence.
Latest firmware-source CI is also green: 7b0b20b / 46499363071, 585 contracts
and package job pass (E-20261130-194); release job skipped.
Earlier firmware-source CI was also green: 6f73fed / 46494926717, 585 contracts
and package job pass (E-20261130-184); release job skipped.
Earlier firmware-source CI was also green: daef69d / 46296028829, 585 contracts
and package job pass (E-20261129-172); release job skipped.
Earlier firmware-source CI was also green: f1c2dab / 46294316346, 585 contracts
and package job pass (E-20261129-162); release job skipped.
Earlier firmware-source CI was also green: 6002b84 / 46178295403, 585 contracts
and package job pass (E-20261128-152); release job skipped.
Earlier firmware-source CI was also green: a6f459d / 46128347695, 585 contracts
and package job pass (E-20261128-132); release job skipped.
Earlier firmware-source CI was also green: 9a6e4f1 / 46088531617, 585 contracts
and package job pass (E-20261128-122); release job skipped.
Earlier firmware-source CI was also green: 665e70c / 46085319751, 585 contracts
and package job pass (E-20261128-112); release job skipped.
Earlier firmware-source CI was also green: 7dd139a / 46083705379, 585 contracts
and package job pass (E-20261128-102); release job skipped.
Earlier firmware-source CI was also green: ac476f3 / 46033025127, 585 contracts
and package job pass (E-20261127-102); release job skipped.

- E-20261122-62: CI 45028884831 on 32809ef has 575 passing contracts
  but fails WPF CS0246 on the referenced ChromaEffect type. Review and
  commit the missing dependency with the ongoing RGB work, then rerun
  Windows packaging/smoke on published source. A local working-tree
  build and the independent 20-stage firmware replay do not prove a
  clean-main Windows package. Preserve other in-progress desktop edits.

- E-20261122-72: Windows CI 45033468390 on 0dd1ab7 has 576 passing
  contracts but WPF still fails CS0246 ChromaEffect at line 2884.
  Complete/review the separate pending desktop helper dependency
  before claiming a published package; firmware 21/21 is independent.

- E-20261123-92: Windows CI 45072940309 on 4e934a4 has 576 passing
  contracts but WPF still fails CS0246 ChromaEffect at line 2885.
  Complete/review the separate pending desktop helper dependency
  before claiming a published package; firmware 22/22 is independent.

- E-20261123-102: Windows CI 45077139967 on d17cbba has 578 passing
  contracts but WPF still fails CS0246 ChromaEffect at line 2937.
  Complete/review the separate pending desktop helper dependency
  before claiming a published package; firmware validation is independent.
