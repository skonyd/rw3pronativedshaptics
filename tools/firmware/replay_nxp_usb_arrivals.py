"""USB0 descriptor arrivals through original IRQ/class/ring and I2S paths."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys

from unicorn import UC_HOOK_CODE, UC_MEM_READ, UC_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_PRIMASK
from nxp_usb_audio_out import UsbAudioOut, USB, USB_IRQ, BIT, ACTIVE, MPS, ENDPOINT, word
from replay_nxp_calibration_time import CalibrationLab, validate_record
from replay_nxp_loop import PERSISTENT
from replay_nxp_rgb_spi import audio_stream
from replay_nxp_clock import check_motor_trace
from simulate_audio_haptics import RETURN, STOCK_SHA256, USB_RING, tone, USB_RX
from simulate_audio_haptics import verify
from usb_audio_trace import gip_audio, inspect, packets

WRITE, READ, PRODUCED, CONSUMED = 0x20008F9C, 0x20008F98, 0x20008FA8, 0x20008FA0
CAPACITY = 6144


class UsbLab(CalibrationLab):
    def __init__(self, image, dsp, *, priority=0x60, usb_factory=UsbAudioOut, **options):
        super().__init__(image, dsp, **options)
        self.usb = usb_factory(self, priority=priority)
        self.rx_callbacks = []
        self.cpu.hook_add(UC_HOOK_CODE, self.observe_receive, begin=USB_RX, end=USB_RX)

    def observe_receive(self, cpu, pc, size, data):
        self.rx_callbacks.append({'bus_cycle': self.timer.cycles, 'inside_wait': self.cal_clock.active is not None})


def slot(index):
    return bytes((0x60, 0x23, index % 255 + 1, 0xC0, 0x81, 0)) + tone(index, ((80,), (190,)))


def scheduled_cases(image, dsp):
    reports = {}
    for name, offsets, masked, disabled, priority in (
            ('odd_deadline', [2401], False, False, 0x60),
            ('timer_overlap', [12030], False, False, 0x20),
            ('four_nominal_slots', [96000 * i for i in range(1, 5)], False, False, 0x60),
            ('masked_four', [96000 * i for i in range(1, 5)], True, False, 0x60),
            ('disabled_four', [96000 * i for i in range(1, 5)], False, True, 0x60)):
        print('USB arrivals:', name, file=sys.stderr, flush=True)
        lab = UsbLab(image, dsp, priority=priority)
        for i, offset in enumerate(offsets):
            packet = slot(i)
            lab.cal_clock.schedule(offset, str(i), lambda p=packet: lab.usb.receive(p))
        if masked: lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 1)
        if disabled: lab.irq.enabled &= ~(1 << USB_IRQ)
        lab.call_wait(1000)
        callbacks_during_wait = len(lab.rx_callbacks)
        accepted = 1 if masked or disabled else len(offsets)
        verify(sum(r['accepted'] for r in lab.usb.arrivals) == accepted and
               len(lab.rx_callbacks) == (0 if masked or disabled else accepted),
               'Masked/disabled USB descriptor arrivals were fabricated or overwritten')
        if masked or disabled:
            verify(word(lab.cpu, WRITE) == 0 and word(lab.cpu, PRODUCED) == 0 and lab.usb.asserted(),
                   'Unserviced USB transfer reached the audio ring')
            lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 0); lab.irq.enabled |= 1 << USB_IRQ
            lab.irq.service(instruction_limit=200000)
        expected = b''.join(slot(i)[6:] for i in range(accepted))
        verify(word(lab.cpu, WRITE) == 192 * accepted and word(lab.cpu, PRODUCED) == 192 * accepted and
               lab.cpu.mem_read(USB_RING, len(expected)) == expected and len(lab.rx_callbacks) == accepted and
               lab.usb.check_descriptor()[0] & ACTIVE and not lab.usb.asserted(),
               'Original USB IRQ/copy/class rearm did not preserve accepted slots')
        verify(all(e['inside_calibration_wait'] and 0 <= e['actual_bus_cycle'] - e['due_bus_cycle'] <= 3
                   for e in lab.cal_clock.delivered), 'USB arrival deadline was not honored inside the wait')
        if name == 'odd_deadline': verify(lab.cal_clock.delivered[0]['actual_bus_cycle'] == 2403, 'Odd deadline was rounded early')
        if name == 'timer_overlap':
            verify(lab.cal_clock.delivered[0]['ipsr'] == 25 and
                   any(e['event'] == 'entry' and e.get('irq') == USB_IRQ and e.get('return') == '0xfffffff1'
                       for e in lab.irq.trace), 'USB did not preempt the original MRT handler')
        for r in lab.cal_clock.records: validate_record(r)
        reports[name] = {'events': lab.cal_clock.delivered, 'arrivals': lab.usb.arrivals,
                         'callbacks_during_wait': callbacks_during_wait, 'callbacks_after_release': len(lab.rx_callbacks),
                         'modeled_not_accepted_without_armed_descriptor': len(offsets) - accepted,
                         'ring_pcm_sha256': hashlib.sha256(expected).hexdigest(),
                         'checked_irq_returns': lab.irq.checked_returns, 'irq_trace': lab.irq.trace,
                         'original_wait': lab.cal_clock.records, 'explicit_irq_priority': priority}
    return reports


def capacity_cases(image, dsp):
    reports = {}
    for free in (0, 4, 5, 100, 191, 192, CAPACITY):
        lab = UsbLab(image, dsp)
        offset = CAPACITY - 64
        occupancy = CAPACITY - free
        lab.cpu.mem_write(WRITE, struct.pack('<I', offset))
        lab.cpu.mem_write(PRODUCED, struct.pack('<II', occupancy, 0))
        lab.cpu.mem_write(USB_RING, b'\xA5' * CAPACITY)
        packet = slot(0)
        verify(lab.usb.receive(packet), 'Capacity fixture did not reach USB hardware buffer')
        lab.irq.service(instruction_limit=200000)
        copied = 192 if free >= 192 else max(0, free - 4)
        expected = bytearray(b'\xA5' * CAPACITY)
        for i in range(copied): expected[(offset + i) % CAPACITY] = packet[6 + i]
        verify(lab.cpu.mem_read(USB_RING, CAPACITY) == expected and word(lab.cpu, WRITE) == (offset + copied) % CAPACITY and
               word(lab.cpu, PRODUCED) == occupancy + copied and word(lab.cpu, 0x20008FC0) == 192 and
               lab.usb.check_descriptor()[0] & ACTIVE, 'Original ring capacity/partial-copy accounting differs from oracle')
        reports[str(free)] = {'free_bytes_fixture': free, 'copied_bytes': copied,
                              'original_received_payload_statistic': word(lab.cpu, 0x20008FC0),
                              'write_offset': word(lab.cpu, WRITE), 'ring_sha256': hashlib.sha256(expected).hexdigest()}
    # Completed descriptors must not be overwritten while IRQ service is blocked.
    lab = UsbLab(image, dsp)
    verify(lab.usb.receive(slot(0)), 'First pending packet rejected')
    address = lab.usb.check_descriptor()[1]
    original = bytes(lab.cpu.mem_read(address, MPS))
    verify(not lab.usb.receive(slot(1)) and lab.cpu.mem_read(address, MPS) == original,
           'Unarmed USB descriptor silently overwrote its pending payload')
    wrap = UsbLab(image, dsp)
    wrap.cpu.mem_write(PRODUCED, struct.pack('<II', 0xFFFFFF80, 3))
    wrap.cpu.mem_write(CONSUMED, struct.pack('<II', 0xFFFFFF80, 3))
    wrap.usb.receive(slot(0)); wrap.irq.service(instruction_limit=200000)
    verify(struct.unpack('<II', wrap.cpu.mem_read(PRODUCED, 8)) == (0x40, 4), 'Original USB producer lost 64-bit carry')
    return {'ring_states': reports, 'pending_descriptor_payload_retained': True, 'producer_64bit_carry_checked': True,
            'partial_free_states_are_supplied_not_claimed_normal_stream_reachability': True}


def guard_cases(image, dsp):
    rejected, ignored = [], []
    for name, access, address, size in (('byte_read', UC_MEM_READ, USB, 1),
                                       ('unknown_register', UC_MEM_READ, USB + 0x10, 4),
                                       ('readonly_info', UC_MEM_WRITE, USB + 4, 4)):
        try: UsbAudioOut.validate(access, address, size)
        except RuntimeError: rejected.append(name)
        else: raise RuntimeError('Unknown USB register silently accepted')
    lab = UsbLab(image, dsp)
    for name, packet in (('over_mps', bytes(229)), ('mutable_packet', bytearray(198))):
        try: lab.usb.receive(packet)
        except RuntimeError: rejected.append(name)
        else: raise RuntimeError('Invalid supplied USB packet accepted')
    for name, second in (('unknown_descriptor_flags', False), ('unmodeled_second_buffer', True)):
        invalid = UsbLab(image, dsp)
        address = invalid.usb.descriptor + (4 if second else 0)
        value = 1 if second else word(invalid.cpu, address) | 0x40000000
        invalid.cpu.mem_write(address, struct.pack('<I', value))
        try: invalid.usb.receive(slot(0))
        except RuntimeError as e:
            verify(str(e) == 'Unmodeled USB buffer/descriptor geometry', 'Wrong USB descriptor rejection')
            rejected.append(name)
        else: raise RuntimeError('Unknown USB descriptor silently accepted')
    # No interrupt flag, then an interrupt with an active descriptor: neither
    # may invent a receive callback or copy to the PCM ring.
    lab.irq.pend(USB_IRQ); lab.irq.service(instruction_limit=200000)
    lab.usb.registers[0x20] |= BIT; lab.irq.service(instruction_limit=200000)
    verify(not lab.rx_callbacks and word(lab.cpu, PRODUCED) == 0 and lab.usb.check_descriptor()[0] & ACTIVE,
           'USB IRQ alone fabricated a completed transfer')
    for size in (0, 6, 197, 199, 200):
        lab = UsbLab(image, dsp)
        verify(lab.usb.receive(bytes(size)), 'In-range USB packet did not reach descriptor')
        lab.irq.service(instruction_limit=200000)
        verify(len(lab.rx_callbacks) == 1 and word(lab.cpu, PRODUCED) == 0 and
               lab.usb.check_descriptor()[0] & ACTIVE, 'Original non-198-byte completion became audio or failed to rearm')
        ignored.append(size)
    full = UsbLab(image, dsp); full.usb.receive(bytes(228)); full.irq.service(instruction_limit=200000)
    verify(not full.rx_callbacks and word(full.cpu, PRODUCED) == 0 and
           not full.usb.check_descriptor()[0] & ACTIVE and full.cpu.mem_read(ENDPOINT + 0x2A, 1) == b'\1',
           'Full-MPS/no-short-packet boundary was silently treated as completed audio')
    # The original audio callback checks length, not the six header bytes.
    lab = UsbLab(image, dsp); packet = b'\0' * 6 + slot(0)[6:]
    lab.usb.receive(packet); lab.irq.service(instruction_limit=200000)
    verify(word(lab.cpu, PRODUCED) == 192 and lab.cpu.mem_read(USB_RING, 192) == packet[6:],
           'Original length-only audio routing was silently replaced with host header validation')
    return {'rejected': rejected, 'non_audio_completion_lengths': ignored,
            'full_mps_retains_busy_without_callback_or_rearm': True,
            'no_flag_or_active_descriptor_does_not_complete': True,
            'original_callback_accepts_198_bytes_without_header_validation': True}


def captured_packets(path):
    slots = []
    def collect(endpoint, packet, pcm):
        verify(endpoint == 3 and len(packet) == 198, 'Unexpected captured wired audio endpoint/size')
        slots.append(packet)
    summary, _ = inspect(path, 1, on_audio_slot=collect)
    # Independent descriptor bytes recorded during wired enumeration.
    verify(any(b'\x07\x05\x03\x01\xE4\0\1' in p for _, p in packets(path)), 'Wired EP3 descriptor missing')
    verify(len(slots) == 6552, 'Pinned wired slot count changed')
    return slots[3000:3064], summary


def capture_case(image, dsp, slots):
    lab = UsbLab(image, dsp)
    # More than one ring's worth: explicitly consume only after real priming.
    consumed, primed_at = [], None
    from simulate_audio_haptics import TX, DMA_SUBMIT, ZERO
    from unicorn.arm_const import UC_ARM_REG_R2, UC_ARM_REG_R3
    for i, packet in enumerate(slots):
        verify(gip_audio(packet)[1] == packet[6:] and lab.usb.receive(packet), 'Recorded packet not accepted')
        lab.irq.service(instruction_limit=200000)
        if lab.cpu.mem_read(0x20008F92, 1) == b'\1' and primed_at is None: primed_at = i
        if primed_at is not None:
            lab.cpu.ctl_flush_tb()  # Honor the new interior endpoint after USB/DMA paths were translated.
            lab.replay.call(TX, DMA_SUBMIT, 0, 0)
            address, size = lab.cpu.reg_read(UC_ARM_REG_R2), lab.cpu.reg_read(UC_ARM_REG_R3)
            verify(address != ZERO and size == 192 and lab.cpu.mem_read(address, size) == slots[len(consumed)][6:],
                   'Original I2S selection lost recorded USB PCM order/bytes')
            consumed.append(bytes(lab.cpu.mem_read(address, size)))
    # Original TX read/cumulative indices advance here; no host cursor writes.
    while len(consumed) < len(slots):
        lab.cpu.ctl_flush_tb()
        lab.replay.call(TX, DMA_SUBMIT, 0, 0)
        address, size = lab.cpu.reg_read(UC_ARM_REG_R2), lab.cpu.reg_read(UC_ARM_REG_R3)
        verify(address != ZERO and size == 192 and lab.cpu.mem_read(address, size) == slots[len(consumed)][6:],
               'Original captured PCM drain differs')
        consumed.append(bytes(lab.cpu.mem_read(address, size)))
    verify(primed_at == 16 and word(lab.cpu, PRODUCED) == word(lab.cpu, CONSUMED) == 192 * len(slots),
           'Original capture priming/count/consumption changed')
    return {'packets': len(slots), 'primed_on_packet_index': primed_at, 'consumed_bytes': sum(map(len, consumed)),
            'original_payload_sha256': hashlib.sha256(b''.join(p[6:] for p in slots)).hexdigest(),
            'selected_i2s_pcm_sha256': hashlib.sha256(b''.join(consumed)).hexdigest(),
            'checked_irq_returns': lab.irq.checked_returns,
            'i2s_read_calls_are_supplied_not_dma_bus_playback': True}


def integration_stream(image, dsp, *, candidate=True, enabled=True):
    lab = UsbLab(image, dsp, candidate=candidate, audio_enabled=enabled, pin_changes=((70, 0),))
    # Replace only the host harness's old direct-callback receive backend.
    # Original firmware branches/ISR/class code are never patched for USB.
    def receive(packet, end=RETURN):
        verify(end == RETURN and len(packet) == 198 and gip_audio(packet) is not None,
               'Unsupported integrated USB receive request')
        before, callbacks = word(lab.cpu, PRODUCED), len(lab.rx_callbacks)
        verify(lab.usb.receive(packet), 'Integrated USB descriptor was not armed')
        lab.irq.service(instruction_limit=200000)
        verify(word(lab.cpu, PRODUCED) == before + 192 and len(lab.rx_callbacks) == callbacks + 1 and
               lab.usb.check_descriptor()[0] & ACTIVE and not lab.usb.asserted(),
               'Integrated real USB IRQ did not copy/rearm exactly one payload')
    lab.replay.receive_usb = receive
    _, result, pwm, combined = audio_stream(image, dsp, [tone(i, ((80, 190), (110, 230))) for i in range(64)],
                                           candidate=candidate, lab=lab)
    verify(lab.iterations == 127 == lab.calls[0x2B538] and len(lab.rx_callbacks) == 64 and
           len(lab.usb.arrivals) == 64 and all(a['accepted'] for a in lab.usb.arrivals) and
           word(lab.cpu, PRODUCED) == word(lab.cpu, CONSUMED) == 12288 and
           not lab.armed and not lab.shifted and not lab.irq.active and not lab.irq.frames,
           'USB/PCM/DMA/foreground stream did not complete and drain')
    return lab, {**result, 'iterations': lab.iterations, 'usb_irq_callbacks': len(lab.rx_callbacks),
                  'checked_irq_returns': lab.irq.checked_returns, 'combined_spi_i2s_batches': combined,
                  'runtime_sensa_frame_checks': len(lab.observed_decodes), 'source_pcm_preserved': True,
                  'usb_host_delivery_at_supplied_i2s_boundaries': True}, pwm


def integrated_cases(image, dsp):
    variants, reports = [], []
    for candidate in (False, True):
        print('USB integrated stock/disabled:', candidate, file=sys.stderr, flush=True)
        lab, report, idle = integration_stream(image, dsp, candidate=candidate, enabled=False)
        variants.append((bytes(lab.cpu.mem_read(0x20000000, 0x13D28)),
                         bytes(lab.cpu.mem_read(0x40100000, 8192)),
                         tuple(lab.cpu.reg_read(r) for r in PERSISTENT), idle,
                         lab.usb.registers, lab.usb.arrivals, lab.rx_callbacks, lab.release_bus.frames))
        reports.append(report)
    verify(variants[0] == variants[1] and reports[0] == reports[1], 'Real USB backend changed disabled candidate state')
    print('USB integrated active stereo', file=sys.stderr, flush=True)
    lab, active, pwm = integration_stream(image, dsp)
    check_motor_trace(pwm, idle)
    verify(lab.values()[10] >= 1 and lab.values()[1] == 0 and
           lab.values()[5] == len(lab.observed_decodes) > 1, 'USB source did not render checked frames and stop')
    return {'inactive_pair': {**reports[0], 'shared_ram_compared_bytes': 0x13D28, 'usb_ram_compared_bytes': 8192,
                              'stock_disabled_match': True},
            'active': {**active, 'independent_active_palms_idle_triggers_and_final_drain_checked': True},
            'scope': 'Original USB IRQ/class backend plus existing descriptor/FIFO schedule; independent arrivals tested separately'}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('dsp', type=Path); parser.add_argument('wired', type=Path)
    args = parser.parse_args(); image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    slots, capture = captured_packets(args.wired)
    report = {'scheduled': scheduled_cases(image, dsp), 'capacity': capacity_cases(image, dsp),
              'guards': guard_cases(image, dsp), 'captured': capture_case(image, dsp, slots),
              'capture_source': capture, 'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
              'physical_usb_timing_or_console_authentication_proven': False,
              'input_sha256': {'stock': hashlib.sha256(image).hexdigest(), 'dsp': hashlib.sha256(dsp).hexdigest(),
                               'wired_capture': hashlib.sha256(args.wired.read_bytes()).hexdigest()}}
    report['integrated'] = integrated_cases(image, dsp)
    print(json.dumps(report, indent=2))


if __name__ == '__main__': main()
