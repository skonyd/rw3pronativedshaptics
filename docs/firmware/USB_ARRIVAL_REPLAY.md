# Original USB0 audio OUT descriptors and arrivals

2026-11-28. **Bounded offline replay; untested on hardware.** Stock NXP
v2.04.00 and the simulator-only DSP binary remain unchanged. No physical
USB access, firmware upload, driver or service change.

The independently committed [USB0 base stage](USB_AUDIO_OUT_REPLAY.md)
is preserved and freshly reconciled against its committed validation.
This extension adds strict register/descriptor, capacity, edge-completion,
64-packet and DMA/Sensa controls; these are complementary bounded fixtures.

## New receive path

Earlier replays call `0x28C80` directly with a supplied USB event. The new
backend runs the original controller initializer, endpoint control and
receive request, supplies a packet to the resulting USB SRAM descriptor,
retires its ACTIVE/count fields and raises USB0 IRQ28. The original vector
`0x23160`, SDK ISR, bounce-buffer copy, class callback and `0x28C80` audio
receiver execute. The original callback rearms the next receive request.
The host does not directly write the audio ring or fabricate its callback.

The wired capture contains endpoint descriptor `07 05 03 01 E4 00 01`:
isochronous OUT endpoint **0x03**, maximum **228 bytes**. Recorded GIP
audio slots are **198 bytes**: six header bytes plus 192 stereo PCM bytes.
The original application requests **200 bytes**, while the original USB
driver arms an MPS-sized 228-byte descriptor and uses a USB SRAM bounce
buffer at `0x40100240`. Descriptor table, data base, single-buffer state,
known descriptor flags and unused-buffer state are checked explicitly.

Configured class/stream state, callback wiring, register readiness and
NVIC enable/priority are supplied fixtures. This is not completed board
boot, enumeration, a host control-transfer stack or Xbox authentication.
Only the observed USB register/descriptor subset is implemented; unknown
registers, widths, flags and second-buffer configurations reject.

## Arrivals during original CPU waits

Five scenes use the preceding [calibration clock](CALIBRATION_TIME_REPLAY.md)
to deliver packets independently inside original `0x1FF70` execution:

- An odd deadline at modeled bus cycle 2401 delivers at 2403, after the
  supplied instruction budget reaches it, never before the deadline.
- A higher-priority USB event at cycle 12030 arrives inside original MRT
  IRQ9 and USB IRQ28 preempts it with the checked nested exception return.
- Four nominal 1 ms slots, at supplied 96 MHz bus-cycle deadlines, all
  traverse the original ISR/copy/class chain before the next arrival.
- With PRIMASK masking, the first packet stays in the completed descriptor;
  three later arrivals are modeled as not accepted because it is unarmed.
  They do not overwrite the pending bytes or invent receive completions.
- Disabling only NVIC USB IRQ28 produces the same held-descriptor behavior
  while other timer IRQs can continue. Re-enabling services the original
  pending transfer, copies exactly its PCM and rearms reception.

The single-buffer no-arm result is a defined peripheral fixture, not a
measured host retry/isochronous electrical-bus result. Token/SOF/CRC rules,
PHY scheduling and independently measured hardware IRQ priorities remain
open. Deadline, delivery cycle, PC, IPSR, callback counts and original
wait/IRQ traces remain in the validation report.

## Capacity and completion boundaries

Seven supplied ring states check free space 0/4/5/100/191/192/6144 at a
wrapped write offset. An independent byte oracle checks the complete
6144-byte ring and cursors. Original code copies a full 192 bytes when
space permits, otherwise reserves four bytes or copies nothing. Partial
free-space states are sensitivity fixtures, not a claim they occur in
normal streaming. The original 64-bit producer carry is checked too.

Crucially, the received-payload statistic still increases by 192 even if
zero PCM bytes fit. **USB descriptor acceptance, ring acceptance and
actuator rendering are separate evidence.** A received-byte counter
alone cannot establish that the waveform reached playback.

Seven invalid register/packet/descriptor controls reject. A pending IRQ
without a completed descriptor produces no receive callback or audio.
Completion lengths 0/6/197/199/200 invoke the original callback but add
no PCM, then rearm. A full **228-byte** packet is a different boundary:
the original 200-byte request remains busy without an application callback
or an active replacement descriptor. The test retains that state as an
unsupported recovery requirement, not successful audio reception.

The original audio callback recognizes 198-byte length and does not
validate the six header bytes before copying. That behavior is preserved
in an explicit negative-provenance control; it is not silently replaced
with host validation. Normal fixtures independently validate GIP framing.
These boundary observations are not a demonstrated physical device defect.

Future candidate policy needs explicit oversized/full-MPS completion
handling, bounded request/buffer sizing, header validation and accounting
for actually admitted PCM bytes. No such firmware patch is installed here.

## Recorded PCM and combined output

The pinned wired capture has 6552 audio slots. Its existing 3000–3063
excerpt supplies 64 original packets to the real descriptor/IRQ backend.
Original priming occurs on packet index 16. Original I2S TX selections then
consume all 12,288 PCM bytes in order, through ring wraps, with identical
payload hashes. Read calls for this isolated selection test are supplied;
it is not a separate DMA-bus timing proof.

The combined fixture replaces only the host harness's earlier direct-
callback receive adapter. It now invokes the USB descriptor/IRQ chain,
then retains the existing original I2S DMA descriptor/FIFO schedule and
foreground/Sensa pipeline. One stock/disabled pair and an active stereo
run check all 64 packets, PCM preservation, original dispatch/decoded
frames, positive palm outputs, idle triggers and final idle drain.
The active run checks 127 iterations, 64 USB callbacks, 1927 exception
returns, nine combined SPI/I2S batches and seven independent Sensa frames.
Shared 81,192-byte RAM, 8192-byte USB SRAM, registers and receive traces
are compared for the disabled pair. This combined acceptance still delivers USB packets at
supplied I2S boundaries; fully independent USB/I2S clocks in one whole-
system run remain the next integration step. Independent arrival during
CPU waits is checked separately above.

See [public validation and provenance](validation/20261128-usb-arrivals.json)
for exact counts and full normal/optimized report equality. Previous
stage reports are retained only after input/source/import/runtime/hash
audits; stage counts are not a whole-device completion percentage.

## Remaining work

The [2026-11-29 extension](USB_RECOVERY_AND_TIMELINE.md) combines independent
USB and supplied 48k DMA word deadlines during original CPU waits, retaining
losses/underruns. It executes original disconnected-endpoint cancel/rearm;
active cancellation is not stop. Connected EPSKIP/bus reset, continuous
foreground DSP publication on that timeline, physical FIFO timing and
independent elapsed-time motor stop remain open.
Physical clocks, ADC/radio behavior, full boot, console authentication,
bootloader image acceptance, image placement and safe hardware recovery
remain unverified. Neither whole-device equivalence nor a flashable image
is claimed.

```powershell
$env:PYTHONPATH = 'TestResults/firmware-lab/deps'
python -B tools/firmware/replay_nxp_usb_arrivals.py `
  TestResults/firmware-lab/images/Dev2FW.bin `
  TestResults/firmware-lab/publication-final-20261122/audio_haptics.bin `
  TestResults/firmware-lab/wired.pcap
# Repeat with -O; compare complete parsed JSON reports.
```

Suite stage: `nxp-usb-arrivals`. Original firmware/capture binaries remain local.
