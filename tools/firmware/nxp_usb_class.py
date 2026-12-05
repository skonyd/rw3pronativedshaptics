"""Original USB class startup plus bounded EP0/EP1/EP3 token model.

No configured/healthy application state is supplied by the host. This models
logical tokens and supplied skip latency, not PHY/console authentication.
"""
import struct
from unicorn import UC_HOOK_MEM_READ, UC_HOOK_MEM_WRITE, UC_MEM_WRITE, UC_PROT_EXEC, UC_PROT_READ
from unicorn.arm_const import UC_ARM_REG_R0, UC_ARM_REG_R4, UC_ARM_REG_R5
from audit_dev2_hex import STOCK_START
from nxp_usb_bus_reset import BusResetUsb, CHANGES, CONTROL
from nxp_usb_audio_out import USB, USB_RAM, USB_IRQ, ACTIVE, word
from nxp_foreground_clock import ForegroundInstructionClock
from replay_nxp_calibration_time import CalibrationLab
from simulate_audio_haptics import RETURN, verify

APP, XBOX_CONFIG, PC_CONFIG = 0x20008F10, 0x2000076C, 0x200004AC
SETUP_PENDING = 1 << 8
DISABLED, STALLED = 1 << 30, 1 << 29
BYTE_COUNT = 0x3FF << 16
USB_CONNECTED = 1 << 16


class ClassRegisters(BusResetUsb):
    def __init__(self, lab, *, skip_cycles=21):
        self.lab, self.cpu = lab, lab.cpu
        verify(type(skip_cycles) is int and 0 <= skip_cycles <= 96000, 'Invalid class skip latency')
        self.skip_cycles, self.skip_pending = skip_cycles, None
        self.skip_requests, self.skip_completions = [], []
        self.accesses, self.acknowledgements, self.arrivals = [], [], []
        self.registers = dict.fromkeys((0, 4, 8, 12, 0x14, 0x18, 0x1C, 0x20, 0x24), 0)
        self.cpu.mem_map(USB, 4096)
        self.cpu.mem_map(USB_RAM, 8192)
        self.cpu.hook_add(UC_HOOK_MEM_READ, self.read, begin=USB, end=USB + 4095)
        self.cpu.hook_add(UC_HOOK_MEM_WRITE, self.write, begin=USB, end=USB + 4095)

    def update_skip(self):
        pending = self.skip_pending
        if pending is None or self.lab.timer.cycles < pending['due']:
            return
        bit = pending['bit']
        index = bit.bit_length() - 1
        selected = self.registers[0x18] >> index & 1
        address = self.registers[8] + index * 8 + selected * 4
        self.cpu.mem_write(address, struct.pack('<I', word(self.cpu, address) & ~ACTIVE))
        self.registers[0x14] &= ~bit
        self.skip_completions.append({**pending, 'actual': self.lab.timer.cycles, 'descriptor': hex(address)})
        self.skip_pending = None

    def write(self, cpu, access, address, size, value, data):
        if address == USB:
            self.validate(access, address, size)
            verify(value & ~(CHANGES | CONTROL | SETUP_PENDING) == 0, 'Unmodeled class USB state bits')
            old = self.registers[0]
            self.registers[0] = (value & CONTROL) | (old & (CHANGES | SETUP_PENDING) & ~value)
            self.accesses.append((access, address, size))
            return
        if address == USB + 0x14 and value:
            self.validate(access, address, size)
            verify(access == UC_MEM_WRITE and value & (value - 1) == 0 and value < 1 << 10
                   and self.skip_pending is None and self.registers[0] & USB_CONNECTED and not self.registers[0x1C],
                   'Unmodeled class skip mask, overlap or double buffer')
            now = self.lab.timer.cycles
            self.registers[0x14] = value
            self.skip_pending = {'requested': now, 'due': now + self.skip_cycles, 'bit': value}
            self.skip_requests.append(dict(self.skip_pending))
            self.accesses.append((access, address, size))
            return
        super().write(cpu, access, address, size, value, data)

    def descriptor(self, endpoint, incoming=False):
        verify(type(endpoint) is int and endpoint in (0, 1, 3) and not self.registers[0x1C],
               'Unmodeled class endpoint or buffering mode')
        index = endpoint * 2 + int(incoming)
        address = self.registers[8] + index * 8
        command = word(self.cpu, address)
        return index, address, command

    def transfer_buffer(self, command, *, control_in=False):
        buffer = (self.registers[12] & 0xFFC00000) | ((command & 0xFFFF) << 6)
        count = (command & BYTE_COUNT) >> 16
        # The SDK places control-IN data just before the setup buffer.
        start = USB_RAM + (0x180 if control_in else 0x1C0)
        verify(not command & (DISABLED | STALLED) and start <= buffer < USB_RAM + 0x1600
               and buffer + count <= USB_RAM + 0x1600, 'Unmodeled active class descriptor or buffer')
        return buffer, count

    def setup(self, packet):
        verify(isinstance(packet, bytes) and len(packet) == 8 and not self.registers[0] & SETUP_PENDING,
               'Invalid/overlapping setup token')
        verify(not word(self.cpu, self.registers[8]) & DISABLED, 'Control endpoint disabled')
        self.cpu.mem_write(self.registers[12], packet)
        self.registers[0] |= SETUP_PENDING
        self.registers[0x20] |= 1

    def out(self, endpoint, packet):
        verify(isinstance(packet, bytes) and len(packet) <= 228 and not self.registers[0] & SETUP_PENDING,
               'Unmodeled OUT token length or pending SETUP')
        index, address, command = self.descriptor(endpoint)
        if not command & ACTIVE:
            return False
        buffer, count = self.transfer_buffer(command)
        verify(len(packet) <= count, 'OUT exceeds descriptor capacity')
        self.cpu.mem_write(buffer, packet)
        remaining = (count - len(packet)) << 16
        self.cpu.mem_write(address, struct.pack('<I', (command & ~(ACTIVE | BYTE_COUNT)) | remaining))
        self.registers[0x20] |= 1 << index
        self.arrivals.append({'endpoint': endpoint, 'bytes': len(packet), 'cycle': self.lab.timer.cycles})
        return True

    def complete_in(self, endpoint=0):
        index, address, command = self.descriptor(endpoint, incoming=True)
        verify(command & ACTIVE, 'IN status/data is not armed')
        buffer, count = self.transfer_buffer(command, control_in=endpoint == 0)
        payload = bytes(self.cpu.mem_read(buffer, count))
        self.cpu.mem_write(address, struct.pack('<I', command & ~(ACTIVE | BYTE_COUNT)))
        self.registers[0x20] |= 1 << index
        return payload


class ClassLab(CalibrationLab):
    def __init__(self, image, dsp, *, skip_cycles=21, guard=None, pc_vector_byte=None):
        super().__init__(image, dsp, candidate=False)
        if dsp is None:
            verify(guard is None and self.cpu.mem_read(STOCK_START, len(image)) == image,
                   'Image-only replay must retain the supplied application bytes')
            self.cpu.mem_protect(STOCK_START, (len(image) + 4095) & ~4095, UC_PROT_READ | UC_PROT_EXEC)
        self.usb = ClassRegisters(self, skip_cycles=skip_cycles)
        # Stock USB SRAM clear and actual config/class initialization. No fake
        # endpoint objects, callback registrations or application-ready writes.
        self.replay.call(0x86F4, RETURN, USB_RAM, 8192, instruction_limit=100000)
        verify(all(self.cpu.mem_read(a, 1) == b'\0' for a in (0x200021CC, 0x20000A59, APP + 0x115)),
               'Class startup inherited synthetic healthy flags')
        if guard is not None:
            verify(pc_vector_byte is None and 0 < len(guard) <= 256 and word(self.cpu, 0x20000754) == 0x25E95,
                   'Invalid callback guard or unexpected stock registration')
            self.cpu.mem_map(0x120000, 4096)
            self.cpu.mem_write(0x120000, guard)
            self.cpu.mem_write(0x20000754, struct.pack('<I', 0x120001))
        config, bind_start, bind_end, device_callback = XBOX_CONFIG, 0x9542, 0x955E, 0x253C1
        handles = (0x104, 0x108)
        if pc_vector_byte is not None:
            # A reserved fifth PC class record reads byte 4 from address zero.
            # Supply just that data byte from the explicitly modeled ROM boundary.
            verify(type(pc_vector_byte) is int and 0 <= pc_vector_byte <= 255, 'Invalid PC ROM boundary byte')
            self.cpu.mem_write(4, bytes([pc_vector_byte]))
            self.cpu.mem_write(0x20001057, b'\1')
            config, bind_start, bind_end, device_callback = PC_CONFIG, 0x9560, 0x9584, 0x29075
            handles = (0x8, 0xC, 0x10C, 0x110)
        self.wait_clock = self.release_wait_clock = False
        self.clock_model = ForegroundInstructionClock(self)
        self.clock_model.enabled = True
        self.replay.call(0x25AD4, RETURN, 4, config, APP, instruction_limit=500000)
        verify(self.cpu.reg_read(UC_ARM_REG_R0) == 0 and word(self.cpu, APP) == USB_RAM,
               'Original USB class initialization failed')
        self.cpu.reg_write(UC_ARM_REG_R4, APP)
        self.cpu.reg_write(UC_ARM_REG_R5, config)
        self.replay.call(bind_start, bind_end, instruction_limit=200000)
        self.usb.device = word(self.cpu, APP)
        self.usb.handle = word(self.cpu, self.usb.device + 8)
        verify(word(self.cpu, self.usb.device + 0x10) == 0x2597D and word(self.cpu, config + 4) == device_callback
               and all(word(self.cpu, APP + offset) for offset in handles),
               'Actual class/application binding differs')
        self.irq.enabled |= 1 << USB_IRQ
        self.irq.priorities[USB_IRQ] = 0x60
        self.irq.level_sources[USB_IRQ] = self.usb.asserted
        self.replay.call(0x26DF8, RETURN, self.usb.handle, 0, 0)

    def service(self):
        self.irq.service(instruction_limit=500000)

    def reset_usb(self):
        self.usb.bus_reset()
        self.service()

    def control(self, request):
        self.usb.setup(request)
        self.service()
        if request[0] & 0x80:
            expected_length = int.from_bytes(request[6:8], 'little')
            verify(0 < expected_length <= 1024, 'Unsupported control-read data length')
            data = bytearray()
            for _ in range((expected_length + 63) // 64 + 1):
                if not self.usb.descriptor(0, incoming=True)[2] & ACTIVE:
                    break
                chunk = self.usb.complete_in()
                verify(len(chunk) <= 64, 'Control packet exceeds the 64-byte maximum')
                data.extend(chunk)
                self.service()
            verify(not self.usb.descriptor(0, incoming=True)[2] & ACTIVE and 0 < len(data) <= expected_length,
                   'Control read did not complete within the requested length')
            verify(self.usb.out(0, b''), 'Control-read status OUT was not armed')
            self.service()
            return bytes(data)
        data = self.usb.complete_in()
        self.service()
        verify(not data, 'Expected a zero-length control status')
        return data

    def configure(self):
        self.control(bytes.fromhex('0005070000000000'))
        self.control(bytes.fromhex('0009010000000000'))
        self.control(bytes.fromhex('010b010001000000'))

    def command(self, packet, *, dispatch=True):
        verify(self.usb.out(1,packet),'Original EP1 OUT is not armed')
        self.service()
        if dispatch:
            self.dispatch_command()

    def dispatch_command(self):
        self.replay.call(0x1CA84, RETURN, instruction_limit=500000)
