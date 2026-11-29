"""Stock USB receive and original I2S DMA reload on independent supplied clocks."""
import argparse
import hashlib
import json
from pathlib import Path
import sys

from nxp_usb_i2s_timeline import UsbI2sTimeline
from nxp_usb_audio_out import word
from replay_nxp_usb_arrivals import UsbLab, slot, PRODUCED, CONSUMED
from replay_nxp_calibration_time import validate_record
from simulate_audio_haptics import STOCK_SHA256, USB_RING, TAP_BUFFER, verify


def scene(image, dsp, *, candidate=False, count=24, **schedule):
    lab = UsbLab(image, dsp, candidate=candidate, budget=7)
    lab.drain()  # Original SPI transfer completes before the timed audio scene.
    verify(word(lab.cpu, TAP_BUFFER + 192) == 0, 'Timeline candidate tap must be explicitly inactive')
    timeline = UsbI2sTimeline(lab, [slot(i) for i in range(count)], **schedule)
    for _ in range(20):
        # Original CPU busy wait, actual ISR instructions and shared fractional
        # MRT/motor/WWDT time. No direct application callback or TX calls.
        lab.call_wait(1000)
        if timeline.word_index == timeline.limit_blocks * 48: break
    report = timeline.report()
    verify(len(lab.rx_callbacks) == len(timeline.accepted) and
           word(lab.cpu, PRODUCED) == word(lab.cpu, CONSUMED) == report['pcm_bytes'] and
           not lab.usb.asserted() and not lab.dma.asserted() and
           not lab.irq.active and not lab.irq.frames and word(lab.cpu, TAP_BUFFER + 192) == 0,
           'Independent USB/DMA scene retained unserviced data or an exception frame')
    for record in lab.cal_clock.records: validate_record(record)
    report.update({'checked_irq_returns': lab.irq.checked_returns,
                   'original_wait_calls': len(lab.cal_clock.records),
                   'calibration_wait_bus_cycles': sum(r['bus_cycles'] for r in lab.cal_clock.records),
                   'supplied_cycles_per_observed_instruction': 7,
                   'usb_callbacks': len(lab.rx_callbacks), 'foreground_dsp_publishing_in_this_scene': False})
    snapshot = (bytes(lab.cpu.mem_read(USB_RING, 6144)), bytes(lab.cpu.mem_read(0x20008F98, 24)),
                [(t['due'], t['descriptor'], t['source'], t['silent']) for t in timeline.transfers],
                [(a['bytes'], a['accepted']) for a in lab.usb.arrivals], lab.usb.registers)
    return report, snapshot


def cases(image, dsp):
    print('Independent timeline: stock', file=sys.stderr, flush=True)
    stock, expected = scene(image, dsp, limit_blocks=55)
    print('Independent timeline: disabled candidate', file=sys.stderr, flush=True)
    disabled, actual = scene(image, dsp, candidate=True, limit_blocks=55)
    verify(expected == actual and stock['source_accepted_sha256'] == disabled['i2s_fifo_sha256'] and
           stock['pcm_bytes'] == disabled['pcm_bytes'] and stock['usb_callbacks'] == disabled['usb_callbacks'],
           'Disabled candidate changed independent PCM/cursors/descriptor selection')
    # Disabled hooks still execute original plus added instructions. Counting
    # those inside IRQs intentionally changes virtual elapsed work; do not hide
    # it by asserting equal timestamps or full RAM containing timer state.
    reports = {'stock_disabled': {'stock': stock, 'disabled': disabled,
                                 'pcm_ring_cursors_and_descriptor_selection_match': True,
                                 'compared_ring_bytes': 6144, 'compared_cursor_bytes': 24,
                                 'wait_bus_cycle_difference': disabled['calibration_wait_bus_cycles'] - stock['calibration_wait_bus_cycles'],
                                 'exact_all_timing_or_all_ram_equivalence_claimed': False}}
    for name, count, schedule in (
            ('late_usb_phase', 24, {'phase': 95003, 'limit_blocks': 55}),
            ('usb_irq_mask_early_arrival', 24, {'mask_usb': (5 * 96000, 9 * 96000), 'limit_blocks': 65}),
            ('usb_irq_mask_late_arrival', 24, {'phase': 95003, 'mask_usb': (5 * 96000, 9 * 96000), 'limit_blocks': 65}),
            ('usb_pause_and_reprime', 48, {'pause_after': 24, 'pause_cycles': 36 * 96000, 'limit_blocks': 120})):
        print('Independent timeline:', name, file=sys.stderr, flush=True)
        report, _ = scene(image, dsp, count=count, **schedule)
        lost = 4 if name == 'usb_irq_mask_early_arrival' else 3 if name == 'usb_irq_mask_late_arrival' else 0
        verify(report['not_accepted_packets'] == lost,
               f'Independent schedule lost/fabricated a USB acceptance: {name}: {report["not_accepted_packets"]} versus {lost}')
        if name == 'usb_pause_and_reprime':
            transfers = report['dma_blocks']
            active = [i for i, row in enumerate(transfers) if not row['silent']]
            gaps = [b - a - 1 for a, b in zip(active, active[1:]) if b > a + 1]
            verify(len(gaps) == 1 and gaps[0] > 16, 'USB pause did not exercise original underrun/repriming')
            report['silence_gap_blocks'] = gaps
        reports[name] = report
    return reports


def guard_cases(image, dsp):
    lab = UsbLab(image, dsp, budget=7)
    rejected = []
    for name, options in (('phase_zero', {'phase': 0}), ('phase_bool', {'phase': True}),
                          ('fast_usb', {'usb_period': 95999}), ('bad_pause', {'pause_after': 24}),
                          ('bad_mask', {'mask_usb': (9, 2)}), ('unbounded', {'limit_blocks': 100000})):
        try: UsbI2sTimeline(lab, [slot(i) for i in range(24)], **options)
        except RuntimeError: rejected.append(name)
        else: raise RuntimeError('Invalid timeline accepted: ' + name)
    return rejected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('dsp', type=Path)
    args = parser.parse_args(); image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    report = {'cases': cases(image, dsp), 'rejected': guard_cases(image, dsp),
              'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
              'input_sha256': {'stock': hashlib.sha256(image).hexdigest(), 'dsp': hashlib.sha256(dsp).hexdigest()}}
    print(json.dumps(report, indent=2))


if __name__ == '__main__': main()
