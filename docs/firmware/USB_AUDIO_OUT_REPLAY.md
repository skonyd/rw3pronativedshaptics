# Stock USB0 audio OUT during calibration

2026-11-28. **Bounded offline replay, untested on hardware.** The stock
controller image is v2.04.00. The simulator DSP binary is unchanged.

The [earlier audio replay](AUDIO_HAPTICS_REPLAY.md) starts at the
application callback with a prepared USB event and audio buffer. This
stage starts at a USB0 endpoint descriptor. Original code initializes the
driver, configures isochronous endpoint `0x03` with a 228-byte maximum
packet, and arms the audio receive through `0x28DBC`. The fixture
supplies the already-negotiated stream flags, callback pointers and
IRQ28 priority. The application requests 200 bytes; the original driver
arms the OUT descriptor for the 228-byte endpoint maximum.

The harness puts captured bytes into the descriptor's USB RAM buffer,
records the remaining count, clears ACTIVE and asserts the endpoint
completion bit. The original USB0 vector `0x23160` runs, acknowledges
the status bit, dispatches through `0x28670` and enters `0x28C80`.
The driver copies the slot to the application buffer. The application
copies 192 PCM bytes to the ring, discarding the six-byte header, and
rearms the descriptor. The fixture checks the entire 6,144-byte ring
against a separately built byte oracle and verifies the final application
buffer, cursor, acknowledgments and rearmed USB RAM address.

| Scene | Result |
| --- | --- |
| Three exact 198-byte wired capture slots | Three original IRQ28 entries, 576 PCM bytes around the wrap, final cursor 384 |
| One completion with PRIMASK set, then a second attempted arrival | First slot stays in USB RAM, ring unchanged during the wait. The single-descriptor model rejects the second attempt without overwriting the buffer. After unmasking, one IRQ delivers the first 192 bytes and rearms. |
| Synthetic 196-byte short packet, then a captured 198-byte packet | Two IRQs and two rearms. The short packet adds zero ring bytes and the next valid packet adds 192. |

The original calibration helper runs in all three scenes. Supplied
arrivals are 96,000 model cycles apart at the 96 MHz fixture clock.
These are chosen 1 ms deadlines. The capture's USBPcap timestamp groups
the first three slots in one URB and does not provide their individual
wire timestamps. A busy-descriptor rejection is a harness boundary;
physical buffering behavior during a masked USB interrupt is unverified.
In the wrap scene, two arrivals occur during CTIMER3's modeled handler
and IRQ28 enters as a nested exception under the supplied priorities.

The [validation record](validation/20261128-usb-audio-out.json) pins
input hashes and records matching normal, optimized and suite-stage
reports. This stage leaves USB negotiation, USB-to-I²S FIFO pacing during
the same wait, whole-foreground instruction timing and independent
elapsed-time motor stop open.

```powershell
$lab = 'TestResults/firmware-lab'
$env:PYTHONPATH = "$lab/deps"
python -B tools/firmware/replay_nxp_usb_out.py `
  "$lab/images/Dev2FW.bin" "$lab/publication-final-20261122/audio_haptics.bin" `
  "$lab/wired.pcap" --address 1
```

Suite stage: `nxp-usb-audio-out`.
