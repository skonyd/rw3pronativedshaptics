"""USB0 reset-change status and stock SDK reset, not enumeration/authentication.

The existing audio fixture's device callback is intentionally retained and its
rejection is measured. No application reset completion is fabricated.
"""
from unicorn import UC_MEM_WRITE
from nxp_usb_skip import UsbSkip
from nxp_usb_audio_out import USB
from simulate_audio_haptics import verify

RESET_CHANGE, DEVICE_IRQ = 1 << 26, 1 << 31
CHANGES, CONTROL = 0x0F000000, 0x000100FF


class BusResetUsb(UsbSkip):
    def write(self, cpu, access, address, size, value, data):
        if address == USB:
            self.validate(access, address, size)
            verify(access == UC_MEM_WRITE and value & ~(CHANGES | CONTROL) == 0,
                   'Unmodeled USB reset/change control bits')
            old = self.registers[0]
            self.registers[0] = (value & CONTROL) | (old & CHANGES & ~value)
            self.accesses.append((access, address, size)); return
        super().write(cpu, access, address, size, value, data)

    def bus_reset(self):
        verify(not self.registers[0] & CHANGES and self.registers[0] & 0x10000,
               'Reset event overlap or no DCON request')
        # Supplied host reset: hardware returns the address to zero and raises
        # DRES_C + DEV_INT. Descriptor cleanup must be done by stock instructions.
        self.registers[0] = self.registers[0] & ~0x7F | RESET_CHANGE
        self.registers[0x20] |= DEVICE_IRQ
