"""Interrupt an encoded audio frame with a real compiled producer fault.

Synthetic IRQ18 is an explicitly labeled test shim, not USB/authentication.
The negative mutation changes Unicorn memory only, never an image or device.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from capstone import Cs, CS_ARCH_ARM, CS_MODE_THUMB, CS_MODE_MCLASS
from unicorn import UC_HOOK_CODE
from nxp_dsp_stream import META, metadata, symbols, FixedPointOracle
from replay_nxp_publication import Lab, expected_frame
from simulate_audio_haptics import DSP, LEVELS, USB_RING, RING, RETURN, FRAME_ENCODER, PUBLISHER, STOCK_SHA256, tone, verify
from replay_nxp_usb_arrivals import UsbLab, slot, PRODUCED
from nxp_usb_audio_out import BIT, word
from nxp_usb_audio_window import install as install_irq_patch, ADDRESS


def epoch_branch(binary):
    decoder = Cs(CS_ARCH_ARM, CS_MODE_THUMB | CS_MODE_MCLASS); decoder.detail = True
    code = list(decoder.disasm(binary[0xC00:0x1000], PUBLISHER)); found = []
    for a, b, compare, branch in zip(code, code[1:], code[2:], code[3:]):
        if not (a.mnemonic.startswith('ldr') and b.mnemonic.startswith('ldr') and compare.mnemonic == 'cmp' and
                branch.mnemonic == 'beq' and branch.size == 2 and len(a.operands) == len(b.operands) == 2): continue
        if (a.operands[1].mem.disp, b.operands[1].mem.disp) not in ((80, 76), (META + 80 - LEVELS, META + 76 - LEVELS)): continue
        verify(a.operands[1].mem.base == b.operands[1].mem.base and
               compare.operands[0].reg == a.operands[0].reg and compare.operands[1].reg == b.operands[0].reg,
               'Unrecognized epoch comparison registers')
        found.append((branch.address, branch.operands[0].imm, bytes(branch.bytes)))
    verify(len(found) == 1, 'Missing/ambiguous candidate epoch guard')
    return found[0]


def scenario(image, binary, api, mutation=False):
    lab = Lab(image, binary); cpu = lab.cpu
    cpu.mem_write(0x200240C0, struct.pack('<I', 1)); cpu.mem_write(0x200139F4, struct.pack('<I', 100))
    def feed(i):
        cpu.mem_write(USB_RING, tone(i, ((80, 190), (110, 230))))
        lab.replay.call(api['audio_haptics_stream_enqueue'], RETURN, USB_RING, 192)
    feed(0); lab.run(100)
    verify(lab.values()[1] == lab.values()[5] == 1, 'Fault control did not start active audio')
    feed(1)
    shim, irq = 0x20026000, 18
    # PUSH {r4,lr}; LDR r0,invalid; MOV r1,192; LDR r4,producer;
    # BLX r4; POP {r4,pc}. ABI registers restore through real exception frames.
    cpu.mem_write(shim, bytes.fromhex('10b50248c021024ca04710bd') +
                  struct.pack('<II', 0xDEADBEEF, api['audio_haptics_stream_enqueue'] | 1))
    cpu.mem_write(0x8000 + (16 + irq) * 4, struct.pack('<I', shim | 1))
    lab.irq.enabled |= 1 << irq; lab.irq.priorities[irq] = 0x20
    triggered, strong_snapshot_survived_fault = [], []
    def enter(cpu, pc, size, data):
        if not triggered:
            verify(any(cpu.mem_read(LEVELS, 4)), 'Fault was armed on a silent snapshot')
            triggered.append(bytes(cpu.mem_read(LEVELS, 4))); lab.irq.pend(irq)
    def resumed(cpu, pc, size, data):
        if not strong_snapshot_survived_fault and metadata(cpu)['invalid'] == 1:
            verify(cpu.mem_read(LEVELS, 4) == triggered[0] and any(triggered[0]) and
                   metadata(cpu)['live_levels'] == 0, 'Fault test erased its cached positive control')
            strong_snapshot_survived_fault.append(True)
    cpu.hook_add(UC_HOOK_CODE, enter, begin=FRAME_ENCODER, end=FRAME_ENCODER)
    cpu.hook_add(UC_HOOK_CODE, resumed, begin=FRAME_ENCODER + 2, end=FRAME_ENCODER + 2)
    branch, target, original = epoch_branch(binary)
    if mutation:
        displacement = target - branch - 4
        verify(displacement % 2 == 0 and -2048 <= displacement < 2048 and cpu.mem_read(branch, 2) == original,
               'Unsupported in-memory negative-control branch')
        cpu.mem_write(branch, struct.pack('<H', 0xE000 | (displacement // 2 & 0x7FF))); cpu.ctl_flush_tb()
    before = lab.irq.checked_returns
    lab.run(112)
    verify(triggered and strong_snapshot_survived_fault and lab.irq.checked_returns == before + 1 and
           metadata(cpu)['invalid'] == 1 and metadata(cpu)['generation'] > metadata(cpu)['snapshot_generation'],
           'Compiled fault did not interrupt a valid staged frame')
    quiet = expected_frame(bytes(4)).ljust(64, b'\0')
    stopped = lab.values()[10] == 1 and lab.values()[1] == 0 and lab.observed_decodes[-1] == quiet
    verify(stopped != mutation, 'Epoch guard acceptance could not distinguish its in-memory mutation')
    return {'compiled_fault_interrupts': 1, 'cached_strong_frame_survived_until_commit': True,
            'output_stop_passed': stopped, 'in_memory_guard_bypass_rejected': mutation and not stopped,
            'guard_branch': hex(branch), 'no_image_or_device_write': True,
            'mutated_guest_memory_only': mutation, 'decoded_frame_sha256': hashlib.sha256(lab.observed_decodes[-1]).hexdigest()}


def acknowledgement_cases(image, binary):
    reports = {}
    for patched in (False, True):
        lab = UsbLab(image, binary)
        if patched: install_irq_patch(lab.cpu)
        lab.usb.registers[0x24] = BIT  # Only the configured audio source enabled.
        lab.usb.registers[0x20] |= 1 << 2  # Supplied disabled endpoint status.
        verify(lab.usb.receive(slot(0)), 'ACK regression did not accept audio')
        lab.irq.service(instruction_limit=200000)
        verify(lab.usb.registers[0x20] == ((1 << 2) if patched else 0) and
               word(lab.cpu, PRODUCED) == 192 and lab.cpu.mem_read(USB_RING, 192) == slot(0)[6:] and
               len(lab.rx_callbacks) == 1, 'ISR ACK mutation control did not discriminate disabled pending status')
        reports['candidate' if patched else 'stock_negative_control'] = {
            'remaining_disabled_status': lab.usb.registers[0x20], 'pcm_bytes_preserved': 192,
            'disabled_endpoint_dispatch_or_payload_proven': False}
    lab.cpu.mem_write(ADDRESS, bytes(10))
    try: install_irq_patch(lab.cpu)
    except RuntimeError as error: verify('Unexpected stock' in str(error), 'Wrong patch rejection')
    else: raise RuntimeError('Unknown ISR preimage was blindly patched')
    reports['unknown_preimage_rejected'] = True
    return reports


def short_ring_and_elf_controls(image, binary, elf, api):
    lab = Lab(image, binary); lab.cpu.mem_write(0x200240C0, struct.pack('<I', 1))
    oracle = FixedPointOracle()
    for index in range(3):
        address = RING + index * 192; payload = tone(index, ((80, 190), (110, 230)))
        lab.cpu.mem_write(address, payload)
        lab.replay.call(api['audio_haptics_stream_enqueue'], RETURN, address, 192)
        oracle.step(payload, True); oracle.check(lab.cpu, META + 64)
        verify(lab.cpu.mem_read(address, 192) == payload, 'Short-ring source PCM changed')
    verify(metadata(lab.cpu)['processed_pcm'] == 3, 'Short-ring input was skipped')
    lab.replay.call(api['audio_haptics_stream_enqueue_only'], RETURN, RING + 576, 192)
    verify(metadata(lab.cpu)['invalid'] == 1, 'Out-of-range short-ring pointer accepted')
    rejected = []
    for name, candidate_elf, candidate_binary in (
            ('truncated', elf[:40], binary), ('wrong_machine', elf[:18] + b'\xff\xff' + elf[20:], binary),
            ('wrong_text', elf, bytes([binary[0] ^ 1]) + binary[1:])):
        try: symbols(candidate_elf, candidate_binary)
        except RuntimeError: rejected.append(name)
        else: raise RuntimeError('Invalid ELF/binary was accepted: ' + name)
    return {'three_short_ring_slots_byte_exact_with_dsp_oracle': True, 'end_pointer_rejected': True,
            'elf_controls_rejected': rejected, 'physical_wireless_or_radio_path_proven': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('binary', type=Path); parser.add_argument('elf', type=Path)
    args = parser.parse_args(); image, binary, elf = args.stock.read_bytes(), args.binary.read_bytes(), args.elf.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    api = symbols(elf, binary)
    print(json.dumps({'guard': scenario(image, binary, api), 'negative_mutation': scenario(image, binary, api, True),
                      'usb_acknowledgement': acknowledgement_cases(image, binary),
                      'short_ring_and_elf': short_ring_and_elf_controls(image, binary, elf, api),
                      'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
                      'input_sha256': {'stock': hashlib.sha256(image).hexdigest(),
                                       'stream_dsp': hashlib.sha256(binary).hexdigest(), 'stream_elf': hashlib.sha256(elf).hexdigest()}}, indent=2))


if __name__ == '__main__': main()
