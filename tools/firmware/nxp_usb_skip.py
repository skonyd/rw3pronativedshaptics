"""USB0 DCON cancel branch and timed EPSKIP subset, not bus enumeration.

LPC54605 EPSKIP clears the selected buffer's Active bit and its own skip
bit; it does not toggle EPINUSE. Completion latency is a supplied fixture.
"""
import struct
from unicorn import UC_MEM_READ, UC_MEM_WRITE
from replay_nxp_usb_recovery import RecoveryUsb
from nxp_usb_audio_out import USB, BIT, ACTIVE, INDEX, word
from simulate_audio_haptics import RETURN, verify


class UsbSkip(RecoveryUsb):
    def __init__(self, lab, *, skip_cycles=21):
        verify(skip_cycles is None or type(skip_cycles) is int and 0 <= skip_cycles <= 96000,
               'Unsupported supplied USB skip latency')
        self.skip_cycles, self.skip_pending = skip_cycles, None
        self.skip_requests, self.skip_completions = [], []
        super().__init__(lab)
        lab.replay.call(0x26DF8, RETURN, self.handle, 0, 0)
        verify(self.registers[0] == 0x10080, 'Original driver did not assert DCON')
    def update_skip(self):
        if self.skip_pending is None or self.skip_pending['due'] is None: return
        if self.lab.timer.cycles < self.skip_pending['due']: return
        selected = self.registers[0x18] >> INDEX & 1
        address = self.descriptor + selected * 4
        self.cpu.mem_write(address, struct.pack('<I', word(self.cpu, address) & ~ACTIVE))
        self.registers[0x14] &= ~BIT
        self.skip_completions.append({**self.skip_pending, 'actual': self.lab.timer.cycles,
                                      'descriptor': hex(address)})
        self.skip_pending = None
    def read(self, cpu, access, address, size, value, data):
        if address == USB + 0x14:
            self.validate(access, address, size); self.update_skip()
        super().read(cpu, access, address, size, value, data)
    def write(self, cpu, access, address, size, value, data):
        if address == USB and value == 0x10080:
            self.validate(access, address, size); self.registers[0] = value
            self.accesses.append((access, address, size)); return
        if address == USB + 0x14 and value:
            self.validate(access, address, size)
            verify(access == UC_MEM_WRITE and value == BIT and self.skip_pending is None and
                   self.registers[0] & 0x10000 and self.registers[0x18] == self.registers[0x1C] == 0,
                   'Unmodeled skip endpoint, request overlap or buffering mode')
            self.registers[0x14] = BIT
            self.skip_pending = {'requested': self.lab.timer.cycles,
                                 'due': None if self.skip_cycles is None else self.lab.timer.cycles + self.skip_cycles}
            self.skip_requests.append(dict(self.skip_pending)); self.accesses.append((access, address, size)); return
        super().write(cpu, access, address, size, value, data)
