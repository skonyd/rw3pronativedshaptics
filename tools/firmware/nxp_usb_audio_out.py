"""Strict USB0 EP3 OUT descriptor/IRQ fixture, not enumeration or bus timing."""
import struct

from unicorn import UC_HOOK_MEM_READ, UC_HOOK_MEM_WRITE, UC_MEM_READ, UC_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_R0
from simulate_audio_haptics import RETURN, USB_BUFFER, verify

USB, USB_RAM, USB_IRQ = 0x40084000, 0x40100000, 28
EP, INDEX, BIT, ACTIVE = 3, 6, 1 << 6, 1 << 31
CONTEXT, ENDPOINT, CALLBACK, DEVICE, SETTINGS = 0x20025000, 0x20025200, 0x20025300, 0x20025400, 0x20025600
MPS, REQUEST = 228, 200


def word(cpu, address):
    return struct.unpack('<I', cpu.mem_read(address, 4))[0]


class UsbAudioOut:
    def __init__(self, lab, *, priority=0x60):
        self.lab, self.cpu = lab, lab.cpu
        verify(USB_IRQ not in lab.irq.level_sources and priority in (0x20, 0x60, 0xA0), 'Unsupported USB IRQ fixture')
        verify(not any(a <= USB <= b or a <= USB_RAM <= b for a, b, _ in self.cpu.mem_regions()),
               'USB0 fixture pages already owned')
        self.cpu.mem_map(USB, 4096); self.cpu.mem_map(USB_RAM, 8192)
        self.registers = dict.fromkeys((0, 4, 8, 12, 0x14, 0x18, 0x1C, 0x20, 0x24), 0)
        self.accesses, self.acknowledgements, self.arrivals = [], [], []
        self.cpu.hook_add(UC_HOOK_MEM_READ, self.read, begin=USB, end=USB + 4095)
        self.cpu.hook_add(UC_HOOK_MEM_WRITE, self.write, begin=USB, end=USB + 4095)
        lab.replay.call(0x27420, RETURN, 4, DEVICE, SETTINGS)
        verify(lab.cpu.reg_read(UC_ARM_REG_R0) == 0, 'Original USB controller initialization failed')
        self.handle = word(self.cpu, SETTINGS)
        self.cpu.mem_write(SETTINGS + 4, struct.pack('<HBBB', MPS, EP, 1, 0))
        lab.replay.call(0x26DF8, RETURN, self.handle, 2, SETTINGS + 4)
        verify(lab.cpu.reg_read(UC_ARM_REG_R0) == 0, 'Original USB endpoint configuration failed')
        self.cpu.mem_write(0x20008F10, struct.pack('<I', DEVICE))
        self.cpu.mem_write(DEVICE + 8, struct.pack('<III', self.handle, 0x357F4, 0x23A25))
        self.cpu.mem_write(DEVICE + 0x14 + INDEX * 12, struct.pack('<II', 0x28671, ENDPOINT))
        self.cpu.mem_write(ENDPOINT, struct.pack('<II', DEVICE, CALLBACK))
        self.cpu.mem_write(CALLBACK, struct.pack('<I', 0x28C81))
        self.cpu.mem_write(CONTEXT + 0x108, struct.pack('<I', ENDPOINT))
        self.cpu.mem_write(CONTEXT + 0x115, b'\1')
        self.cpu.mem_write(0x20000778, struct.pack('<I', CONTEXT))
        self.cpu.mem_write(0x200021CC, b'\1')  # Explicit configured audio class state, not authentication.
        self.cpu.mem_write(0x20000A59, b'\1')  # Original stream-active gate allows original receive re-arm.
        self.cpu.mem_write(0x20000A92, b'\0')  # Wired/alternate PCM ring fixture.
        self.cpu.mem_write(0x20008F92, b'\0')
        self.cpu.mem_write(0x20008F98, bytes(24))
        self.cpu.mem_write(ENDPOINT + 0x28, b'\0')
        self.cpu.mem_write(ENDPOINT + 0x2A, b'\0')
        lab.replay.call(0x25348, RETURN, ENDPOINT, EP, USB_BUFFER, REQUEST)
        verify(lab.cpu.reg_read(UC_ARM_REG_R0) == 0, 'Original USB class receive request failed')
        self.descriptor = self.registers[8] + INDEX * 8
        self.check_descriptor()
        lab.irq.enabled |= 1 << USB_IRQ
        lab.irq.priorities[USB_IRQ] = priority
        lab.irq.level_sources[USB_IRQ] = self.asserted

    @staticmethod
    def validate(access, address, size):
        reads = (0, 4, 8, 12, 0x14, 0x18, 0x1C, 0x20, 0x24)
        writes = (0, 8, 12, 0x14, 0x18, 0x1C, 0x20, 0x24)
        verify(size == 4 and (access == UC_MEM_READ and address - USB in reads or
                             access == UC_MEM_WRITE and address - USB in writes), 'Unmodeled USB0 register/access')

    def read(self, cpu, access, address, size, value, data):
        self.validate(access, address, size)
        cpu.mem_write(address, struct.pack('<I', self.registers[address - USB]))
        self.accesses.append((access, address, size))

    def write(self, cpu, access, address, size, value, data):
        self.validate(access, address, size)
        offset = address - USB
        if offset in (0x20, 0x24): verify(value & ~0xC000FFFF == 0, 'Unsupported USB interrupt mask')
        elif offset == 0: verify(value in (0, 0x80), 'Unmodeled USB device/reset state')
        elif offset in (0x14, 0x18, 0x1C): verify(value == 0, 'Unmodeled USB skip/double-buffer configuration')
        elif offset == 8: verify(value == USB_RAM + 0x100, 'Unexpected original USB descriptor table')
        elif offset == 12: verify(value == USB_RAM + 0x1C0, 'Unexpected original USB data base')
        if offset == 0x20:
            self.registers[offset] &= ~value
            self.acknowledgements.append(value)
        else: self.registers[offset] = value
        self.accesses.append((access, address, size))

    def asserted(self):
        return bool(self.registers[0x20] & self.registers[0x24])

    def check_descriptor(self):
        command = word(self.cpu, self.descriptor)
        address = (self.registers[12] & 0xFFC00000) | ((command & 0xFFFF) << 6)
        control = command & ~(ACTIVE | (1023 << 16) | 0xFFFF)
        verify(address == USB_RAM + 0x240 and control in (0x04000000, 0x14000000) and
               (command >> 16) & 1023 <= MPS and self.registers[0x1C] == 0 and
               word(self.cpu, self.descriptor + 4) == 0x04000000,
               'Unmodeled USB buffer/descriptor geometry')
        return command, address

    def receive(self, packet):
        verify(isinstance(packet, bytes) and len(packet) <= MPS, 'Packet exceeds explicit USB EP3 fixture')
        command, address = self.check_descriptor()
        accepted = bool(command & ACTIVE)
        if accepted:
            count = (command >> 16) & 1023
            verify(count == MPS and len(packet) <= count, 'Original USB receive descriptor was not fully armed')
            self.cpu.mem_write(address, packet)
            command = (command & ~(ACTIVE | (1023 << 16))) | (count - len(packet)) << 16
            self.cpu.mem_write(self.descriptor, struct.pack('<I', command))
            self.registers[0x20] |= BIT
        self.arrivals.append({'bus_cycle': self.lab.timer.cycles, 'bytes': len(packet),
                              'accepted': accepted, 'buffer': hex(address), 'descriptor_after': hex(command)})
        return accepted
