"""Guarded replay-only USB ISR patch for an audio-only interrupt window.

Stock acknowledges raw INTSTAT before applying INTEN. Masking other sources
would lose their pending status; the candidate acknowledges enabled bits only.
This is an application-code candidate patch, not a device/bootloader write.
"""
from simulate_audio_haptics import verify

ADDRESS = 0x277EA
ORIGINAL = bytes.fromhex('016a0162426a02ea0105')
CANDIDATE = bytes.fromhex('016a426a114001620d46')


def install(cpu):
    verify(cpu.mem_read(ADDRESS, len(ORIGINAL)) == ORIGINAL, 'Unexpected stock USB ISR acknowledgement code')
    cpu.mem_write(ADDRESS, CANDIDATE); cpu.ctl_flush_tb()
    return {'address': hex(ADDRESS), 'original': ORIGINAL.hex(), 'candidate': CANDIDATE.hex(),
            'guest_memory_patch_only': True}
