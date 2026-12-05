"""Check the original controller USB classes against local USBPcap traces."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from unicorn.arm_const import UC_ARM_REG_PRIMASK

from nxp_usb_audio_out import ACTIVE, word
from nxp_usb_bus_reset import RESET_CHANGE
from nxp_usb_class import APP, ClassLab
from replay_nxp_usb_out import RING_CURSOR, RING_SIZE
from simulate_audio_haptics import STOCK_SHA256, USB_RING, verify
from usb_audio_trace import inspect, packets

GIP_PENDING, GIP_PACKET = 0x20005492, 0x20005595
AUDIO_CLASS_READY, STREAM_ACTIVE = 0x200021CC, 0x20000A59


def control_and_commands(path, address):
    requests = {}
    descriptor_pairs = {}
    commands = []
    for _, record in packets(path):
        bus, device, endpoint, transfer, size = struct.unpack_from('<HHBBI', record, 17)
        if device != address or (endpoint, transfer) not in ((0x80, 2), (1, 1)):
            continue
        header_size, irp = struct.unpack_from('<HQ', record)
        if endpoint == 0x80:
            verify(28 <= header_size <= len(record) and size <= len(record) - header_size,
                   'Truncated control transfer in wired capture')
            data = record[header_size:header_size + size]
            key = (bus, irp)
            # USBPcap stages 0 and 3 are the SETUP and completed control read.
            if record[27] == 0 and len(data) == 8 and data[:2] == b'\x80\x06':
                if data[2] == 0 and data[3] in (1, 2):
                    requests[key] = data
            elif record[27] == 3 and key in requests:
                request = requests.pop(key)
                verify(len(data) == int.from_bytes(request[6:], 'little') and 2 <= len(data) <= 1024
                       and data[1] == request[3], 'Unsupported captured descriptor response')
                previous = descriptor_pairs.setdefault(request, data)
                verify(previous == data, 'Conflicting captured descriptor bytes')
        elif not record[16] & 1:
            verify(27 <= header_size <= len(record) and size <= len(record) - header_size,
                   'Truncated interrupt OUT transfer in wired capture')
            data = record[header_size:header_size + size]
            # Limit the scenario to the two observed normal startup message types.
            if data and data[0] in (0x05, 0x09):
                verify(4 < len(data) <= 64 and data[3] == len(data) - 4,
                       'Unsupported captured GIP command framing')
                commands.append(data)
    verify({request[3] for request in descriptor_pairs} == {1, 2},
           'Capture must include paired device and configuration descriptors')
    return descriptor_pairs, commands


def capture_inputs(path, address):
    descriptor_pairs, commands = control_and_commands(path, address)
    verify([command[0] for command in commands] == [0x05, 0x09],
           'Wired capture must include the bounded 0x05/0x09 startup sequence')
    slots = []

    def keep_slot(endpoint, packet, pcm):
        if (endpoint == 3 and len(packet) == 198 and len(pcm) == 192 and len(slots) < 2
                and any(pcm) and all(pcm != previous for _, previous in slots)):
            slots.append((packet, pcm))

    inspect(path, address, keep_slot)
    verify(len(slots) == 2, 'Missing two distinct active wired EP3 PCM slots')
    return descriptor_pairs, commands, slots


def endpoint_armed(lab, endpoint):
    return bool(lab.usb.descriptor(endpoint)[2] & ACTIVE)


def run_case(image, dsp, evidence, *, guard=None, skip_cycles=21):
    descriptors, commands, slots = evidence
    lab = ClassLab(image, dsp, skip_cycles=skip_cycles, guard=guard)
    cycles = []
    for index, (slot, pcm) in enumerate(slots):
        if index:
            # Reset raised under PRIMASK must remain pending until unmasked.
            lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 1)
            lab.usb.bus_reset()
            lab.service()
            verify(lab.usb.registers[0] & RESET_CHANGE and endpoint_armed(lab, 1),
                   'Masked reset changed application descriptors before service')
            lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 0)
            lab.service()
        else:
            lab.reset_usb()
        verify(not lab.usb.registers[0] & (RESET_CHANGE | 0x7F)
               and not any(endpoint_armed(lab, ep) for ep in (1, 3))
               and lab.cpu.mem_read(APP + 0x115, 2) == bytes(2),
               'Stock class reset did not clear endpoint and configuration state')
        for request, expected in descriptors.items():
            verify(lab.control(request) == expected, 'Stock descriptor differs from wired USB capture')
        lab.configure()
        verify(lab.usb.registers[0] & 0x7F == 7 and endpoint_armed(lab, 1),
               'Stock configuration did not apply its address and arm command OUT')
        for packet in commands:
            lab.command(packet, dispatch=False)
            verify(lab.cpu.mem_read(GIP_PACKET, len(packet)) == packet
                   and lab.cpu.mem_read(GIP_PENDING, 1) == b'\1' and endpoint_armed(lab, 1),
                   'Original callback did not deliver and rearm the captured command')
            lab.dispatch_command()
            verify(lab.cpu.mem_read(GIP_PENDING, 1) == b'\0', 'Foreground left a command pending')

        before = bytes(lab.cpu.mem_read(USB_RING, RING_SIZE))
        cursor = word(lab.cpu, RING_CURSOR)
        verify(0 <= cursor < RING_SIZE, 'Invalid PCM ring cursor')
        accepted = lab.usb.out(3, slot)
        if accepted:
            lab.service()
        expected = bytearray(before)
        if accepted:
            for byte in pcm:
                expected[cursor] = byte
                cursor = (cursor + 1) % RING_SIZE
        verify(word(lab.cpu, RING_CURSOR) == cursor and lab.cpu.mem_read(USB_RING, RING_SIZE) == expected,
               'USB audio outcome differs from the independent ring oracle')
        verify(not lab.usb.asserted() and not lab.irq.active and not lab.irq.frames,
               'USB sequence left an unacknowledged or unfinished exception')
        cycles.append({'after_configured_reset': bool(index), 'descriptors_matched': len(descriptors),
                       'commands_dispatched': len(commands), 'ep3_pcm_delivered': accepted,
                       'audio_class_ready': bool(lab.cpu.mem_read(AUDIO_CLASS_READY, 1)[0]),
                       'stream_active': bool(lab.cpu.mem_read(STREAM_ACTIVE, 1)[0]),
                       'ring_cursor': cursor})
    return {'cycles': cycles, 'checked_irq_returns': lab.irq.checked_returns,
            'skip_requests': len(lab.usb.skip_requests), 'skip_completions': len(lab.usb.skip_completions)}


def run_pc_case(image, dsp, capture, address):
    descriptors, _ = control_and_commands(capture, address)
    configuration_sizes = [len(data) for request, data in descriptors.items() if request[3] == 2]
    verify(any(size > 64 for size in configuration_sizes), 'The PC fixture needs a multi-packet configuration read')
    results = {}
    for vector_byte in (0x03, 0xFF):
        lab = ClassLab(image, dsp, pc_vector_byte=vector_byte)
        cycles = []
        for _ in range(2):
            lab.reset_usb()
            verify(not lab.usb.registers[0] & (RESET_CHANGE | 0x7F), 'PC reset did not restore address zero')
            differences = {}
            for request, expected in descriptors.items():
                differences[request.hex()] = pc_descriptor_diff(request, expected, lab.control(request))
            lab.control(bytes.fromhex('0005070000000000'))
            lab.control(bytes.fromhex('0009010000000000'))
            verify(lab.usb.registers[0] & 0x7F == 7 and not lab.usb.asserted()
                   and not lab.irq.active and not lab.irq.frames, 'PC configuration did not finish cleanly')
            cycles.append(differences)
        verify(cycles[0] == cycles[1], 'PC descriptors changed across reset')
        results[hex(vector_byte)] = {'reset_cycles': 2, 'descriptor_differences': cycles[0],
                                     'checked_irq_returns': lab.irq.checked_returns}
    differences = results['0x3']['descriptor_differences']
    verify(differences == results['0xff']['descriptor_differences'], 'PC descriptors depend on the ROM fixture byte')
    return {'cases': results, 'descriptor_lengths': [len(data) for data in descriptors.values()],
            'matched_pc_descriptors_before_and_after_reset': not any(differences.values()),
            'rom_data_byte_is_supplied': True, 'resident_bootloader_executed': False}


def pc_descriptor_diff(request, expected, actual):
    verify(len(actual) == len(expected), 'PC descriptor length differs from the capture')
    # The early class fixture excludes board-time endpoint selection. Permit
    # only endpoint-number and EP0 packet-size differences, and report each.
    permitted = {7} if request[3] == 1 else set()
    if request[3] == 1:
        verify(len(actual) >= 8 and actual[7] in (8, 16, 32, 64) and expected[7] in (8, 16, 32, 64),
               'Invalid PC control endpoint maximum packet size')
    if request[3] == 2:
        cursor = 0
        xusb_interface = False
        while cursor < len(expected):
            verify(cursor + 2 <= len(expected), 'Truncated captured descriptor header')
            size, kind = expected[cursor:cursor + 2]
            verify(2 <= size <= len(expected) - cursor, 'Malformed captured configuration descriptor')
            if kind == 4:
                xusb_interface = expected[cursor + 5:cursor + 8] == b'\xff\x5d\x01'
            elif kind == 5:
                verify(size >= 7, 'Truncated captured endpoint descriptor')
                offset = cursor + 2
                verify(expected[offset] & 0x0F and actual[offset] & 0x0F
                       and (expected[offset] ^ actual[offset]) & 0xF0 == 0,
                       'PC endpoint direction or reserved bits changed')
                permitted.add(offset)
            elif kind == 0x21 and xusb_interface:
                # The XUSB vendor descriptor repeats its following two endpoint addresses.
                following = cursor + size
                verify(size == 17 and expected[following:following + 2] == b'\x07\x05'
                       and expected[following + 7:following + 9] == b'\x07\x05',
                       'Unexpected captured XUSB descriptor layout')
                for field, endpoint in ((cursor + 6, following + 2), (cursor + 13, following + 9)):
                    verify(expected[field] == expected[endpoint] and actual[field] == actual[endpoint],
                           'XUSB vendor endpoint reference disagrees with its standard descriptor')
                    permitted.add(field)
            cursor += size
    changes = [{'offset': i, 'captured': old, 'replayed': new}
               for i, (old, new) in enumerate(zip(expected, actual)) if old != new]
    verify(all(change['offset'] in permitted for change in changes),
           'PC descriptor differs outside the endpoint fields')
    return changes


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path)
    parser.add_argument('dsp', type=Path)
    parser.add_argument('wired_capture', type=Path)
    parser.add_argument('--address', type=int, default=1, choices=range(1, 128), metavar='1..127')
    parser.add_argument('--guard', type=Path, help='Optional separate simulator-only EP1 callback guard')
    parser.add_argument('--pc', action='store_true', help='Replay stock PC enumeration and multi-packet descriptors')
    args = parser.parse_args()
    if args.pc and args.guard:
        parser.error('The EP1 guard applies to Xbox mode only')
    image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock firmware')
    if args.pc:
        print(json.dumps(run_pc_case(image, dsp, args.wired_capture, args.address), indent=2))
        return
    evidence = capture_inputs(args.wired_capture, args.address)
    stock = run_case(image, dsp, evidence)
    cases = {'stock': stock}
    if args.guard:
        cases['guard'] = run_case(image, dsp, evidence, guard=args.guard.read_bytes())
        verify(cases['guard']['cycles'] == stock['cycles'], 'Guard changed exposed USB lifecycle behavior')
    audio = all(cycle['ep3_pcm_delivered'] for result in cases.values() for cycle in result['cycles'])
    print(json.dumps({'cases': cases, 'fresh_ep3_pcm_before_and_after_reset': audio,
                      'audio_boundary': 'verified' if audio else 'captured startup did not arm EP3',
                      'physical_usb_or_console_authentication_verified': False}, indent=2))


if __name__ == '__main__':
    main()
