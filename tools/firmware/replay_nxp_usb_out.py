"""Replay stock USB0 audio OUT descriptor completion during calibration."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from unicorn import UC_HOOK_MEM_READ, UC_HOOK_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_PRIMASK, UC_ARM_REG_R0

from replay_nxp_analog import (
    USB_ACTIVE, USB_DEVICE, USB_DEVICE_INTERFACE, USB_RAM, USB_REGISTERS,
    USB_SETTINGS, initialize_usb_input,
)
from replay_nxp_calibration_time import CalibrationLab, validate_record
from simulate_audio_haptics import RETURN, STOCK_SHA256, USB_BUFFER, USB_RING, verify
from usb_audio_trace import inspect

USB_IRQ, OUT_INDEX, OUT_ADDRESS = 28, 6, 3
OUT_ENDPOINT, OUT_CALLBACK = 0x20022600, 0x28671
AUDIO_CLASS, AUDIO_CALLBACK = 0x20022700, 0x28C81
ARM_AUDIO = 0x28DBC
INTSTAT, INTEN = USB_REGISTERS + 0x20, USB_REGISTERS + 0x24
RING_CURSOR, RING_SIZE = 0x20008F9C, 6144
MAX_PACKET = 228
COUNT_MASK = 0x3FF << 16


def word(cpu, address):
    return struct.unpack('<I', cpu.mem_read(address, 4))[0]


def store(cpu, address, value):
    cpu.mem_write(address, struct.pack('<I', value))


class AudioOut:
    """One negotiated endpoint, with host data placed only in USB-owned RAM."""

    def __init__(self, lab):
        self.lab, self.cpu = lab, lab.cpu
        self.pending, self.acknowledged = 0, []
        cpu = self.cpu
        initialize_usb_input(lab.replay)
        handle = word(cpu, USB_SETTINGS)
        cpu.mem_write(USB_SETTINGS + 4, struct.pack('<HBBB', MAX_PACKET, OUT_ADDRESS, 1, 0))
        lab.replay.call(word(cpu, USB_DEVICE_INTERFACE + 20) & ~1, RETURN, handle, 2, USB_SETTINGS + 4)
        verify(cpu.reg_read(UC_ARM_REG_R0) == 0, 'Original USB audio endpoint configuration failed')

        store(cpu, USB_DEVICE + 0x14 + OUT_INDEX * 12, OUT_CALLBACK)
        store(cpu, USB_DEVICE + 0x18 + OUT_INDEX * 12, OUT_ENDPOINT)
        store(cpu, OUT_ENDPOINT, USB_DEVICE)
        store(cpu, OUT_ENDPOINT + 4, AUDIO_CLASS)
        store(cpu, AUDIO_CLASS, AUDIO_CALLBACK)
        store(cpu, AUDIO_CLASS + 0x108, OUT_ENDPOINT)
        store(cpu, 0x20000778, AUDIO_CLASS)
        for flag in (AUDIO_CLASS + 0x115, 0x200021CC, 0x20000A59):
            cpu.mem_write(flag, b'\x01')
        lab.replay.call(ARM_AUDIO, RETURN)
        verify(cpu.reg_read(UC_ARM_REG_R0) == 0, 'Original audio receive submission failed')
        self.descriptor = word(cpu, USB_REGISTERS + 8) + OUT_INDEX * 8
        self.mask = 1 << OUT_INDEX
        store(cpu, INTEN, self.mask)
        cpu.hook_add(UC_HOOK_MEM_READ, self.read_status, begin=INTSTAT, end=INTSTAT + 3)
        cpu.hook_add(UC_HOOK_MEM_WRITE, self.write_status, begin=INTSTAT, end=INTSTAT + 3)
        lab.irq.enabled |= 1 << USB_IRQ
        lab.irq.priorities[USB_IRQ] = 0x40
        lab.irq.level_sources[USB_IRQ] = lambda: bool(self.pending & word(cpu, INTEN))

    def read_status(self, cpu, access, address, size, value, data):
        verify(address == INTSTAT and size == 4, 'Unsupported USB interrupt-status read')
        store(cpu, INTSTAT, self.pending)

    def write_status(self, cpu, access, address, size, value, data):
        verify(address == INTSTAT and size == 4 and value == self.pending,
               'Original USB handler acknowledged unexpected interrupt bits')
        self.acknowledged.append(value)
        self.pending &= ~value

    def armed(self):
        command = word(self.cpu, self.descriptor)
        verify(command & USB_ACTIVE and (command & COUNT_MASK) >> 16 == MAX_PACKET,
               f'Original USB audio descriptor is not armed for the expected request: {command:#010x}')
        address = (word(self.cpu, USB_REGISTERS + 12) & 0xFFC00000) | ((command & 0xFFFF) << 6)
        verify(USB_RAM <= address <= USB_RAM + 0x2000 - MAX_PACKET,
               'Original OUT descriptor points outside modeled USB RAM')
        return command, address

    def arrive(self, slot):
        verify(0 < len(slot) <= MAX_PACKET, 'Unsupported USB audio OUT slot length')
        verify(not self.pending, 'USB OUT completion remains pending')
        command, address = self.armed()
        self.cpu.mem_write(address, slot)
        remaining = (MAX_PACKET - len(slot)) << 16
        store(self.cpu, self.descriptor, (command & ~(USB_ACTIVE | COUNT_MASK)) | remaining)
        self.pending = self.mask


def run_case(image, dsp, slots, *, blocked_slot=None, wrap=False):
    lab = CalibrationLab(image, dsp)
    usb, cpu = AudioOut(lab), lab.cpu
    start = RING_SIZE - 192 if wrap else 0
    store(cpu, RING_CURSOR, start)
    initial_ring = bytes([0xA5]) * RING_SIZE
    cpu.mem_write(USB_RING, initial_ring)
    _, address = usb.armed()
    verify(lab.irq.service() == 0 and word(cpu, RING_CURSOR) == start, 'USB IRQ ran without a completion')
    cpu.reg_write(UC_ARM_REG_PRIMASK, int(blocked_slot is not None))
    cycles_per_ms = lab.timer.clock_hz // 1000
    for index, slot in enumerate(slots):
        lab.cal_clock.schedule(1000 + index * cycles_per_ms, f'out_{index}', lambda slot=slot: usb.arrive(slot))
    if blocked_slot is not None:
        def check_blocked_arrival():
            descriptor = word(cpu, usb.descriptor)
            packet = bytes(cpu.mem_read(address, MAX_PACKET))
            try:
                usb.arrive(blocked_slot)
            except RuntimeError as error:
                verify(str(error) == 'USB OUT completion remains pending', 'Unexpected OUT arrival rejection')
            else:
                raise RuntimeError('Fixture accepted a second slot before rearm')
            verify(word(cpu, usb.descriptor) == descriptor and bytes(cpu.mem_read(address, MAX_PACKET)) == packet,
                   'Rejected arrival overwrote the completed packet')

        lab.cal_clock.schedule(1000 + cycles_per_ms, 'out_blocked', check_blocked_arrival)
    lab.call_wait(1000)
    record, = lab.cal_clock.records
    validate_record(record)
    verify(len(lab.cal_clock.delivered) == len(slots) + int(blocked_slot is not None) and
           all(event['inside_calibration_wait'] and 0 <= event['actual_bus_cycle'] - event['due_bus_cycle'] < 3
               for event in lab.cal_clock.delivered),
           'USB arrivals did not all land inside the original calibration wait')
    if blocked_slot is not None:
        verify(usb.pending == usb.mask and not usb.acknowledged and
               bytes(cpu.mem_read(USB_RING, RING_SIZE)) == initial_ring,
               'Masked USB interrupt altered audio before dispatch')
        cpu.reg_write(UC_ARM_REG_PRIMASK, 0)
        lab.irq.service()
    expected = bytearray(initial_ring)
    cursor = start
    for slot in slots:
        if len(slot) == 198:
            for byte in slot[6:]:
                expected[cursor] = byte
                cursor = (cursor + 1) % RING_SIZE
    verify(word(cpu, RING_CURSOR) == cursor and bytes(cpu.mem_read(USB_RING, RING_SIZE)) == expected,
           'Stock USB completion did not preserve the expected ring bytes and cursor')
    verify(bytes(cpu.mem_read(USB_BUFFER, len(slots[-1]))) == slots[-1] and
           usb.acknowledged == [usb.mask] * len(slots) and not usb.pending and usb.armed()[1] == address,
           'Original completion did not copy the OUT buffer, acknowledge, and rearm')
    entries = [event for event in lab.irq.trace if event['event'] == 'entry' and event.get('irq') == USB_IRQ]
    verify(len(entries) == len(slots), 'Unexpected number of original USB0 exception entries')
    return {'slot_lengths': [len(slot) for slot in slots], 'ring_cursor': cursor,
            'rejected_arrivals_before_rearm': int(blocked_slot is not None),
            'ring_sha256': hashlib.sha256(expected).hexdigest(),
            'acknowledgments': usb.acknowledged, 'arrivals': lab.cal_clock.delivered,
            'usb_entries': entries, 'calibration_handler_instructions': record['handler_instructions']}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path)
    parser.add_argument('dsp', type=Path)
    parser.add_argument('wired_capture', type=Path)
    parser.add_argument('--address', type=int, default=1)
    args = parser.parse_args()
    image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    slots = []

    def retain(endpoint, slot, payload):
        if endpoint == OUT_ADDRESS and len(slot) == 198 and len(payload) == 192 and len(slots) < 3:
            slots.append(slot)

    inspect(args.wired_capture, args.address, retain)
    verify(len(slots) == 3 and len({slot[6:] for slot in slots}) == 3,
           'Expected three distinct captured wired PCM blocks')
    report = {
        'captured_slots_sha256': hashlib.sha256(b''.join(slots)).hexdigest(),
        'three_arrivals_with_wrap': run_case(image, dsp, slots, wrap=True),
        'masked_completion': run_case(image, dsp, slots[:1], blocked_slot=slots[1]),
        'short_packet_then_valid': run_case(image, dsp, [slots[0][:196], slots[1]]),
        'scope': 'Endpoint state and arrival schedule supplied. No physical USB timing, I2S pacing or independent stop claim.',
    }
    print(json.dumps(report, indent=2))


if __name__ == '__main__':
    main()
