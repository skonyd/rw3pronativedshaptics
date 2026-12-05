"""Validate a compact custom DSP module and assess its Dev2 footprint offline."""
import argparse
from itertools import groupby
import json
from pathlib import Path
import struct

from audit_dev2_hex import STOCK_END, STOCK_SHA256, STOCK_START
from nxp_dsp_stream import CAPACITY, DATA, ENTRY_BYTES, META, FixedPointOracle, metadata, symbols
from replay_nxp_publication import encoder_contracts
from simulate_audio_haptics import (
    DMA_SUBMIT, LEVELS, PUBLICATION, RETURN, STATE, STOCK_MAIN, TAP_BUFFER, TAP_ENABLE, USB_RING, Replay, tone, verify,
    check_application_reset,
)
from validate_dev2_image import sha256

SCATTER_TABLE = 0x36EA4
PRIVATE_RAM = (
    ('filter_state', STATE, 32),
    ('snapshot_levels', LEVELS, 4),
    ('queue_metadata', META, 96),
    ('queue_entries', DATA, CAPACITY * ENTRY_BYTES),
    ('mailbox', TAP_BUFFER, 204),
    ('publication', PUBLICATION, 128),
)


def placement(image, fixed, compact, lease):
    stock_ram = []
    for offset in range(0, 32, 16):
        source, start, size, handler = struct.unpack_from('<4I', image, SCATTER_TABLE - STOCK_START + offset)
        stock_ram.append({'source': hex(source), 'start': hex(start), 'end_exclusive': hex(start + size),
                          'bytes': size, 'handler': hex(handler)})
    stock_bss_end = int(stock_ram[-1]['end_exclusive'], 16)
    stack, = struct.unpack_from('<I', image)
    findings = []
    for name, start, size in (*PRIVATE_RAM, ('separate_lease', 0x20024600, 32)):
        end = start + size
        findings.append({'name': name, 'start': hex(start), 'end_exclusive': hex(end),
                         'bytes': size, 'overlaps_stock_scatter': start < stock_bss_end,
                         'bytes_below_initial_stack': stack - end})

    address = STOCK_START
    ranges = []
    for fill, block in groupby(image):
        size = sum(1 for _ in block)
        if fill in (0, 255):
            ranges.append((size, address, fill))
        address += size
    ranges.sort(reverse=True)
    return {'application_range': [hex(STOCK_START), hex(STOCK_END)],
            'fixed_stream_text_bytes': len(fixed), 'compact_stream_text_bytes': len(compact),
            'saved_text_bytes': len(fixed) - len(compact), 'separate_lease_text_bytes': len(lease),
            'largest_uniform_fill_bytes': ranges[0][0],
            'largest_uniform_fill_runs': [{'start': hex(start), 'end_exclusive': hex(start + length),
                                            'bytes': length, 'fill': hex(fill)}
                                           for length, start, fill in ranges[:4]],
            'uniform_fill_runs_large_enough_for_compact_stream': sum(length >= len(compact)
                                                                    for length, _, _ in ranges),
            'stock_scatter': stock_ram, 'stock_initial_stack': hex(stack), 'simulator_ram': findings,
            'board_flash_placement_verified': False, 'board_ram_placement_verified': False}


def playback_checks(image, module, api):
    replay = Replay(image, module)
    cpu = replay.cpu
    for fill in (b'\xA5', b'\x5A'):
        for _, address, size in PRIVATE_RAM:
            cpu.mem_write(address, fill * size)
        replay.call(api['audio_haptics_boot'], STOCK_MAIN)
        verify(all(cpu.mem_read(address, size) == bytes(size) for _, address, size in PRIVATE_RAM),
               'Module did not clear dirty private state on boot')

    pcm = tone(0, ((80, 190), ()))
    cpu.mem_write(USB_RING, pcm)
    replay.call(api['audio_haptics_tap'], DMA_SUBMIT, 0, 0, USB_RING, len(pcm))
    verify(metadata(cpu)['disabled'] == 1 and metadata(cpu)['processed_pcm'] == 0
           and cpu.mem_read(LEVELS, 4) == bytes(4), 'Boot-default tap was not dormant')
    replay.call(api['audio_haptics_foreground'], 0x2B538)
    verify(cpu.mem_read(PUBLICATION, 128) == bytes(128), 'Dormant foreground touched publication state')

    cpu.mem_write(TAP_ENABLE, struct.pack('<I', 1))
    oracle = FixedPointOracle()
    strengths = []
    for i in range(64):
        pcm = tone(i, ((80, 190), ()) if i < 32 else ((), (110, 230)))
        cpu.mem_write(USB_RING, pcm)
        replay.call(api['audio_haptics_tap'], DMA_SUBMIT, 0, 0, USB_RING, len(pcm))
        verify(cpu.mem_read(USB_RING, len(pcm)) == pcm, 'Tap modified the source PCM')
        oracle.step(pcm, True)
        oracle.check(cpu, META + 64)
        replay.call(api['audio_haptics_stream_snapshot'], RETURN)
        strengths.append(bytes(cpu.mem_read(LEVELS, 4)))
    queue = metadata(cpu)
    verify(queue['processed_pcm'] == queue['accepted_pcm'] == 64 and queue['overflow'] == 0,
           'Module dropped an active PCM block')
    cpu.mem_write(TAP_ENABLE, bytes(4))
    replay.call(api['audio_haptics_stream_snapshot'], RETURN)
    verify(cpu.mem_read(LEVELS, 4) == bytes(4), 'Explicit disable left a nonzero snapshot')
    return {'dirty_boot_controls': 2, 'dormant_by_default': True, 'processed_pcm_blocks': 64,
            'snapshot_sha256': sha256(b''.join(strengths)), 'explicit_disable_zeros_snapshot': True,
            'encoder': encoder_contracts(image, module, encoder_address=api['audio_haptics_encode_frame'])}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('stock', 'fixed', 'fixed_elf', 'compact', 'compact_elf', 'lease'):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    image, fixed, fixed_elf, compact, compact_elf, lease = (
        getattr(args, name).read_bytes() for name in ('stock', 'fixed', 'fixed_elf', 'compact', 'compact_elf', 'lease'))
    verify(sha256(image) == STOCK_SHA256 and len(image) == STOCK_END - STOCK_START, 'Unexpected Dev2 image')
    verify(0 < len(compact) < len(fixed) <= 8192 and 0 < len(lease) <= 4096, 'Unexpected module footprint')
    fixed_report = playback_checks(image, fixed, symbols(fixed_elf, fixed))
    compact_api = symbols(compact_elf, compact, fixed_abi=False)
    compact_report = playback_checks(image, compact, compact_api)
    verify(fixed_report == compact_report, 'Compacting the linked module changed replay behavior')
    reset = check_application_reset(image, compact, candidate_boot=compact_api['audio_haptics_boot'],
                                    regions=tuple((address, size) for _, address, size in PRIVATE_RAM))
    print(json.dumps({'stock_sha256': sha256(image), 'fixed_sha256': sha256(fixed), 'compact_sha256': sha256(compact),
                      'separate_lease_sha256': sha256(lease), 'checks_matched': compact_report,
                      'application_reset': reset, 'placement': placement(image, fixed, compact, lease),
                      'device_image_built': False}, indent=2))


if __name__ == '__main__':
    main()
