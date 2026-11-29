"""Original USB cancel/rearm lifecycle in an explicitly disconnected USB fixture.

This executes the stock driver and callbacks. It does not emulate bus reset,
enumeration, a connected endpoint's EPSKIP handshake or physical disconnect.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys

from unicorn import UC_HOOK_CODE
from unicorn.arm_const import UC_ARM_REG_PRIMASK, UC_ARM_REG_R0, UC_ARM_REG_R1, UC_ARM_REG_R2
from nxp_usb_audio_out import UsbAudioOut, ACTIVE, ENDPOINT, MPS, USB_RAM, word
from replay_nxp_usb_arrivals import UsbLab, slot, WRITE, PRODUCED
from simulate_audio_haptics import RETURN, STOCK_SHA256, USB_BUFFER, USB_RING, USB_RX, verify


class RecoveryUsb(UsbAudioOut):
    def check_descriptor(self):
        # Stock cancellation replaces both descriptors with DISABLED (bit30).
        # A later receive replaces descriptor0; descriptor1 remains disabled.
        # The earlier stage intentionally accepts only its initialization state.
        if word(self.cpu, self.descriptor + 4) != 0x40000000:
            return super().check_descriptor()
        command = word(self.cpu, self.descriptor)
        address = (self.registers[12] & 0xFFC00000) | ((command & 0xFFFF) << 6)
        verify(address == USB_RAM + 0x240 and
               command & ~(ACTIVE | (1023 << 16) | 0xFFFF) in (0x04000000, 0x14000000) and
               (command >> 16) & 1023 <= MPS and self.registers[0x1C] == 0,
               'Unsupported post-cancel descriptor geometry')
        return command, address


class RecoveryLab(UsbLab):
    def __init__(self, image, dsp, **options):
        super().__init__(image, dsp, **options)
        # Same instance/register hooks, only the additional stock-generated
        # inactive descriptor1 encoding is admitted. No guest state is patched.
        self.usb.__class__ = RecoveryUsb
        self.completions = []
        self.cpu.hook_add(UC_HOOK_CODE, self.completion, begin=USB_RX, end=USB_RX)

    def completion(self, cpu, pc, size, data):
        event = cpu.reg_read(UC_ARM_REG_R2)
        self.completions.append({'event': cpu.reg_read(UC_ARM_REG_R1),
                                 'buffer': hex(word(cpu, event)), 'length': word(cpu, event + 4)})

    def cancel(self):
        self.replay.call(0x26C60, RETURN, self.usb.handle, 3, instruction_limit=200000)
        verify(self.cpu.reg_read(UC_ARM_REG_R0) == 0, 'Original USB cancel failed')

    def request(self):
        self.replay.call(0x25348, RETURN, ENDPOINT, 3, USB_BUFFER, 200)
        return self.cpu.reg_read(UC_ARM_REG_R0)


def cases(image, dsp):
    reports, pair = {}, []
    for candidate in (False, True):
        for name in ('armed', 'short', 'full', 'pending_masked', 'pending_serviced',
                     'stream_off', 'class_off', 'context_off', 'repeat_cancel'):
            print('USB recovery:', candidate, name, file=sys.stderr, flush=True)
            lab = RecoveryLab(image, dsp, candidate=candidate)
            if name in ('short', 'full'):
                verify(lab.usb.receive(bytes(197 if name == 'short' else MPS)), 'Abnormal slot was not admitted')
                lab.irq.service(instruction_limit=200000)
            if name == 'full':
                verify(not word(lab.cpu, lab.usb.descriptor) & ACTIVE and not lab.completions and
                       lab.cpu.mem_read(ENDPOINT + 0x2A, 1) == b'\1', 'Full packet did not expose original busy boundary')
                verify(lab.request() == 2, 'Busy full-MPS request falsely reported rearm success')
            if name.startswith('pending_'):
                if name == 'pending_masked': lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 1)
                verify(lab.usb.receive(slot(0)), 'Pending transfer was not admitted')
            if name == 'stream_off': lab.cpu.mem_write(0x20000A59, b'\0')
            if name == 'class_off': lab.cpu.mem_write(0x200021CC, b'\0')
            if name == 'context_off': lab.cpu.mem_write(0x20025000 + 0x115, b'\0')
            lab.cancel()
            if name == 'repeat_cancel':
                for _ in range(3): lab.cancel()
            stopped = name in ('stream_off', 'class_off', 'context_off')
            preceding = 1 if name == 'pending_serviced' else 0
            pcm = slot(0)[6:] if preceding else bytes(192)
            expected_lengths = ([197] if name == 'short' else [198] if preceding else [])
            expected_lengths += [0xFFFFFFFF] * (4 if name == 'repeat_cancel' else 1)
            verify([e['length'] for e in lab.completions] == expected_lengths and
                   all(e['event'] == 2 and e['buffer'] == hex(USB_BUFFER) for e in lab.completions),
                   'Cancel callback length/order/pointer was fabricated')
            verify(word(lab.cpu, WRITE) == 192 * preceding and word(lab.cpu, PRODUCED) == 192 * preceding and
                   lab.cpu.mem_read(USB_RING, 192) == pcm and not lab.usb.asserted(),
                   'Cancellation copied sentinel/pending data or retained a stale interrupt')
            verify(lab.cpu.reg_read(UC_ARM_REG_PRIMASK) == (1 if name == 'pending_masked' else 0),
                   'Cancel changed caller interrupt mask')
            verify(lab.cpu.mem_read(ENDPOINT + 0x2A, 1) == (b'\0' if stopped else b'\1'),
                   'Class busy state does not match actual rearm lifecycle')
            if stopped:
                verify(word(lab.cpu, lab.usb.descriptor) == 0x40000000 and
                       word(lab.cpu, lab.usb.descriptor + 4) == 0x40000000,
                       'Closed stream retained an active descriptor')
                lab.cpu.mem_write(0x20000A59, b'\1')
                lab.cpu.mem_write(0x200021CC, b'\1')
                lab.cpu.mem_write(0x20025000 + 0x115, b'\1')
                verify(lab.request() == 0, 'Stopped stream could not explicitly rearm')
            else:
                verify(lab.usb.check_descriptor()[0] & ACTIVE and lab.request() == 2,
                       'Active stream did not rearm from original callback')
            if name == 'pending_masked':
                lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 0)
                count = len(lab.completions)
                lab.irq.service(instruction_limit=200000)
                verify(len(lab.completions) == count, 'Canceled pending slot produced a stale callback')
            # Verify recovery by new bytes through original IRQ/copy/rearm,
            # rather than by success codes alone. Distinguishable sequence1.
            verify(lab.usb.receive(slot(1)), 'Recovered descriptor rejected next packet')
            lab.irq.service(instruction_limit=200000)
            expected = (slot(0)[6:] if preceding else b'') + slot(1)[6:]
            verify(lab.cpu.mem_read(USB_RING, len(expected)) == expected and
                   word(lab.cpu, PRODUCED) == len(expected) and word(lab.cpu, WRITE) == len(expected) and
                   word(lab.cpu, 0x20008FC0) == len(expected) and
                   lab.usb.check_descriptor()[0] & ACTIVE and not lab.usb.asserted(),
                   'Recovered packet was corrupted, duplicated or not rearmed')
            report = {'cancel_completions': expected_lengths, 'stream_stopped_after_cancel': stopped,
                      'pre_cancel_packet_copied': bool(preceding), 'new_packet_pcm_sha256': hashlib.sha256(expected).hexdigest(),
                      'recovered_pcm_bytes': len(expected), 'final_completions': lab.completions,
                      'original_cancel_called': 4 if name == 'repeat_cancel' else 1,
                      'checked_irq_returns': lab.irq.checked_returns, 'usb_connected_fixture': False}
            snapshot = (name, report, bytes(lab.cpu.mem_read(0x20000000, 0x13D28)),
                        bytes(lab.cpu.mem_read(USB_RAM, 8192)), lab.usb.registers)
            if not candidate: pair.append(snapshot); reports[name] = report
            else: verify(snapshot == pair.pop(0), 'Stock/disabled recovery state differs')
    verify(not pair, 'Disabled comparison omitted cases')
    return reports


def guard_cases(image, dsp):
    rejected = []
    for name, first, second in (('active_second_buffer', None, 0x84000000),
                                 ('unknown_second_buffer', None, 0x08000000),
                                 ('wrong_cancelled_buffer_address', 0x84E4400A, 0x40000000),
                                 ('reserved_cancelled_control', 0xC4E44009, 0x40000000),
                                 ('oversized_cancelled_count', 0x84E54009, 0x40000000)):
        lab = RecoveryLab(image, dsp)
        if first is not None: lab.cpu.mem_write(lab.usb.descriptor, struct.pack('<I', first))
        lab.cpu.mem_write(lab.usb.descriptor + 4, struct.pack('<I', second))
        try: lab.usb.receive(slot(0))
        except RuntimeError: rejected.append(name)
        else: raise RuntimeError('Unsupported recovery descriptor accepted: ' + name)
        verify(not lab.usb.arrivals and not lab.completions and word(lab.cpu, PRODUCED) == 0,
               'Rejected recovery state fabricated completion/data')
    return rejected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('dsp', type=Path)
    args = parser.parse_args(); image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    print(json.dumps({'cases': cases(image, dsp), 'rejected': guard_cases(image, dsp), 'stock_disabled_match': True,
                      'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
                      'connected_skip_or_bus_reset_proven': False,
                      'input_sha256': {'stock': hashlib.sha256(image).hexdigest(),
                                       'dsp': hashlib.sha256(dsp).hexdigest()}}, indent=2))


if __name__ == '__main__': main()
