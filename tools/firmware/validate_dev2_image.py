"""Validate a complete Dev2 application image against stock and USB captures."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from audit_dev2_hex import STOCK_END, STOCK_SHA256, STOCK_START, read_application_hex

IMAGE_SIZE = STOCK_END - STOCK_START
VECTOR_BYTES = 512


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def load_image(path):
    suffix = path.suffix.lower()
    if suffix == '.bin':
        if path.stat().st_size != IMAGE_SIZE:
            raise ValueError(f'Raw Dev2 application must have exactly {IMAGE_SIZE} bytes')
        source = path.read_bytes()
        image, records = source, None
    elif suffix in ('.hex', '.txt') and path.stat().st_size <= 2 * 1024 * 1024:
        source = path.read_bytes()
        image, records = read_application_hex(source.decode('ascii').splitlines())
    else:
        raise ValueError('Expected a Dev2 application .bin or a bounded Intel HEX .hex/.txt')
    if len(image) != IMAGE_SIZE:
        raise ValueError('Incomplete Dev2 application')
    return image, {'file_sha256': sha256(source), 'application_sha256': sha256(image), 'hex_records': records}


def planned_changes(stock, image, manifest):
    if manifest is None:
        if stock != image:
            raise ValueError('Modified images require a manifest with both image hashes and planned flash ranges')
        return []
    if (not isinstance(manifest, dict) or set(manifest) != {'stock_sha256', 'application_sha256', 'regions'}
            or manifest['stock_sha256'] != STOCK_SHA256 or manifest['application_sha256'] != sha256(image)
            or not isinstance(manifest['regions'], list)):
        raise ValueError('Manifest schema or image hashes differ')
    allowed = bytearray(IMAGE_SIZE)
    ranges = []
    for region in manifest['regions']:
        if not isinstance(region, dict) or set(region) != {'start', 'end_exclusive', 'purpose'}:
            raise ValueError('Each region needs start, end_exclusive and purpose')
        start, end = region['start'], region['end_exclusive']
        if (type(start) is not int or type(end) is not int or not STOCK_START <= start < end <= STOCK_END
                or not isinstance(region['purpose'], str) or not region['purpose'].strip()):
            raise ValueError('Invalid application region or missing purpose')
        first, last = start - STOCK_START, end - STOCK_START
        if any(allowed[first:last]):
            raise ValueError(f'Overlapping manifest region at {start:#x}')
        allowed[first:last] = b'\1' * (last - first)
        count = sum(a != b for a, b in zip(stock[first:last], image[first:last]))
        if not count:
            raise ValueError(f'Manifest region at {start:#x} covers no changes')
        ranges.append({'start': hex(start), 'end_exclusive': hex(end), 'changed_bytes': count,
                       'purpose': region['purpose']})
    for offset, (before, after) in enumerate(zip(stock, image)):
        if before != after and not allowed[offset]:
            raise ValueError(f'Undeclared flash change at {STOCK_START + offset:#x}')
    return ranges


def inspect_vectors(stock, image):
    vectors = struct.unpack_from('<128I', image)
    originals = struct.unpack_from('<128I', stock)
    stack, reset = vectors[:2]
    if not 0x20013D28 < stack <= 0x20028000 or stack % 8:
        raise ValueError(f'Initial stack outside aligned Dev2 startup RAM at {stack:#x}')
    for index, target in enumerate(vectors[1:], 1):
        if index > 1 and target == originals[index] and target in (0, 0xFFFFFFFF):
            continue
        address = target & ~1
        if not target & 1 or not STOCK_START + VECTOR_BYTES <= address <= STOCK_END - 2:
            raise ValueError(f'Vector {index} points outside Thumb application code at {target:#x}')
        if image[address - STOCK_START:address - STOCK_START + 2] == b'\xff\xff':
            raise ValueError(f'Vector {index} points at erased bytes at {address:#x}')
    return {'initial_stack': hex(stack), 'reset_vector': hex(reset), 'vector_table_bytes': VECTOR_BYTES}


def replay_image(stock, image, wired_capture, wired_address, pc_capture, pc_address, report):
    from cortex_m_fpu import CortexMFpuInterrupts
    from replay_nxp_startup import run_startup
    from replay_nxp_usb_class import capture_inputs, run_case, run_pc_case
    from simulate_audio_haptics import verify

    startup, _ = run_startup(image, None, until_second=True, interrupt_factory=CortexMFpuInterrupts)
    report['startup_from_reset_vector'] = startup
    xbox = run_case(image, None, capture_inputs(wired_capture, wired_address))
    report['xbox_usb_fixture'] = xbox
    report['xbox_ep3_pcm_before_and_after_reset'] = all(cycle['ep3_pcm_delivered'] for cycle in xbox['cycles'])
    pc = run_pc_case(image, None, pc_capture, pc_address)
    report['pc_usb_fixture'] = pc
    if stock != image and not pc['matched_pc_descriptors_before_and_after_reset']:
        stock_pc = run_pc_case(stock, None, pc_capture, pc_address)
        for variant, case in pc['cases'].items():
            verify(case['descriptor_differences'] == stock_pc['cases'][variant]['descriptor_differences'],
                   'PC USB descriptor differences changed relative to the stock replay')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image', type=Path, help='Exact candidate application .bin or Intel HEX')
    parser.add_argument('--stock', required=True, type=Path, help='Pinned stock v2.04.00 application')
    parser.add_argument('--manifest', type=Path, help='JSON change manifest for a modified image')
    parser.add_argument('--wired-capture', required=True, type=Path)
    parser.add_argument('--wired-address', default=1, type=int, choices=range(1, 128), metavar='1..127')
    parser.add_argument('--pc-capture', required=True, type=Path)
    parser.add_argument('--pc-address', default=17, type=int, choices=range(1, 128), metavar='1..127')
    parser.add_argument('--require-wired-recovery', action='store_true',
                        help='Also require fresh audio through Xbox USB before and after reset')
    parser.add_argument('--wireless-images', type=Path, help='Directory containing pinned Dev1FW.bin and Flash2FW.bin')
    parser.add_argument('--dongle-capture', type=Path, help='Windows USBPcap trace for the stock wireless dongle')
    parser.add_argument('--dongle-address', default=9, type=int, choices=range(1, 128), metavar='1..127')
    parser.add_argument('--preflight', action='store_true',
                        help='Run stock-preserving regressions and report unresolved installation requirements')
    args = parser.parse_args()
    if (args.wireless_images is None) != (args.dongle_capture is None):
        parser.error('--wireless-images and --dongle-capture must be supplied together')
    if args.preflight and args.wireless_images is None:
        parser.error('--preflight requires --wireless-images and --dongle-capture')
    report = {'offline_checks_passed': False, 'hardware_installation_verified': False,
              'resident_bootloader_executed': False, 'independent_rollback_verified': False,
              'coverage': {'startup': 'application reset through second modeled I2C reply',
                           'usb': 'separate initialized USB class fixtures',
                           'target': 'Wolverine V3 Pro Dev2 v2.04.00 application layout'}}
    if args.preflight:
        report['preflight'] = {
            'installation_decision': 'blocked',
            'checks': dict.fromkeys(('artifact_layout', 'startup_and_usb', 'wireless_xbox',
                                     'stock_regressions', 'wired_ep3_pcm'), 'not_run'),
            'requires_separate_evidence': [
                'final updater package and resident bootloader acceptance for this hardware revision',
                'flash and RAM placement over the full runtime including interrupts and worst-case stack',
                'candidate-specific behavior and fault coverage with features enabled in the final image',
                'stock restore with the application unable to start',
                'cold start and reconnect on hardware in wired PC and Xbox modes',
                'physical Xbox adapter pairing, authentication, input, and reconnect',
                'motor bounds and safe stop on disconnect, watchdog reset, and power loss',
                'physical settings persistence and normal game rumble coexistence',
                'battery and charging behavior, suspend/resume, and hardware timing under load',
                'candidate feature activation, timing, and safe fallback on hardware',
            ],
        }
    checks = report.get('preflight', {}).get('checks')
    phase = 'input'
    try:
        stock, stock_metadata = load_image(args.stock)
        if stock_metadata['application_sha256'] != STOCK_SHA256:
            raise ValueError('Stock reference differs from pinned Dev2 v2.04.00')
        image, report['image'] = load_image(args.image)
        manifest_bytes = args.manifest.read_bytes() if args.manifest else None
        manifest = json.loads(manifest_bytes) if manifest_bytes is not None else None
        if manifest_bytes is not None and manifest is None:
            raise ValueError('A supplied manifest must contain a JSON object')
        phase = 'layout'
        report['layout'] = {'start': hex(STOCK_START), 'end_exclusive': hex(STOCK_END),
                            'bytes': len(image), 'stock': image == stock,
                            'changed_regions': planned_changes(stock, image, manifest),
                            'manifest_sha256': sha256(manifest_bytes) if manifest_bytes is not None else None,
                            **inspect_vectors(stock, image)}
        if checks is not None:
            checks['artifact_layout'] = 'passed'
        phase = 'replay'
        report['capture_sha256'] = {}
        for mode, path in (('wired', args.wired_capture), ('pc', args.pc_capture)):
            with path.open('rb') as source:
                report['capture_sha256'][mode] = hashlib.file_digest(source, 'sha256').hexdigest()
        # Import lazily so invalid images can be rejected without loading Unicorn.
        from unicorn import UcError
        try:
            replay_image(stock, image, args.wired_capture, args.wired_address, args.pc_capture, args.pc_address, report)
            if checks is not None:
                checks['startup_and_usb'] = 'passed'
                checks['wired_ep3_pcm'] = 'passed' if report['xbox_ep3_pcm_before_and_after_reset'] else 'blocked'
            if args.wireless_images:
                from replay_dev2_wireless import wireless_checks

                phase = 'wireless_replay'
                report['wireless_xbox'] = wireless_checks(stock, image, args.wireless_images,
                                                          args.dongle_capture, args.dongle_address)
                if checks is not None:
                    checks['wireless_xbox'] = 'passed'
                if args.preflight:
                    phase = 'stock_regressions'
                    from replay_dev2_preflight import stock_regressions

                    regressions = stock_regressions(stock, image)
                    report['preflight']['stock_regressions'] = regressions
                    if any(check['status'] != 'passed' for check in regressions.values()):
                        raise RuntimeError('One or more stock-preserving regressions failed')
                    checks['stock_regressions'] = 'passed'
        except UcError as error:
            raise RuntimeError(f'CPU replay failed: {error}') from error
        if args.require_wired_recovery and not report['xbox_ep3_pcm_before_and_after_reset']:
            phase = 'wired_recovery'
            raise RuntimeError('Captured startup did not deliver fresh Xbox EP3 PCM before and after reset')
        report['offline_checks_passed'] = True
    except (ImportError, OSError, RuntimeError, ValueError) as error:
        report['failure'] = {'phase': phase, 'message': str(error)}
        if checks is not None:
            failed_check = {'input': 'artifact_layout', 'layout': 'artifact_layout',
                            'replay': 'startup_and_usb', 'wireless_replay': 'wireless_xbox',
                            'stock_regressions': 'stock_regressions', 'wired_recovery': 'wired_ep3_pcm'}
            checks[failed_check[phase]] = 'failed'
    print(json.dumps(report, indent=2))
    if not report['offline_checks_passed']:
        return 1
    return 2 if args.preflight else 0


if __name__ == '__main__':
    raise SystemExit(main())
