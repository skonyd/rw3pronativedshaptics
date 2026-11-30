"""Run stock DCON cancellation through a supplied EPSKIP handshake."""
import argparse
import hashlib
import json
import itertools
from pathlib import Path

from unicorn import UC_HOOK_CODE
from unicorn.arm_const import UC_ARM_REG_PRIMASK, UC_ARM_REG_PC
from nxp_usb_skip import UsbSkip
from nxp_usb_audio_out import ACTIVE, ENDPOINT, word
from nxp_foreground_clock import ForegroundInstructionClock
from replay_nxp_calibration_time import CalibrationLab
from replay_nxp_usb_recovery import RecoveryLab
from replay_nxp_usb_arrivals import slot, PRODUCED
from simulate_audio_haptics import STOCK_SHA256, USB_RX, USB_RING, verify


class SkipLab(RecoveryLab):
    def __init__(self, image, dsp, *, skip_cycles=21):
        CalibrationLab.__init__(self, image, dsp)
        self.usb = UsbSkip(self, skip_cycles=skip_cycles)
        self.rx_callbacks, self.completions = [], []
        self.cpu.hook_add(UC_HOOK_CODE, self.observe_receive, begin=USB_RX, end=USB_RX)
        self.cpu.hook_add(UC_HOOK_CODE, self.completion, begin=USB_RX, end=USB_RX)
        self.wait_clock = self.release_wait_clock = False
        self.instruction_clock = ForegroundInstructionClock(self)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('dsp', type=Path)
    args = parser.parse_args(); image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    reports = {}
    for latency in (0, 21, 9000, 48000):
        for stopped, caller_mask in itertools.product((False, True), (0, 1)):
            lab = SkipLab(image, dsp, skip_cycles=latency)
            lab.cpu.reg_write(UC_ARM_REG_PRIMASK, caller_mask)
            if stopped: lab.cpu.mem_write(0x20000A59, b'\0')
            lab.instruction_clock.enabled = True
            lab.cancel()
            lab.instruction_clock.enabled = False
            verify(lab.cpu.reg_read(UC_ARM_REG_PRIMASK) == caller_mask, 'DCON cancel changed the caller interrupt mask')
            verify(len(lab.usb.skip_requests) == len(lab.usb.skip_completions) == 1 and
                   lab.usb.skip_completions[0]['actual'] >= lab.usb.skip_completions[0]['due'] and
                   lab.usb.registers[0x14] == lab.usb.registers[0x18] == 0 and
                   [e['length'] for e in lab.completions] == [0xFFFFFFFF],
                   'Original DCON cancel did not execute a real skip/sentinel callback')
            if stopped:
                verify(not word(lab.cpu, lab.usb.descriptor) & ACTIVE and
                       lab.cpu.mem_read(ENDPOINT + 0x2A, 1) == b'\0', 'Gated cancel retained an active request')
                lab.cpu.mem_write(0x20000A59, b'\1'); verify(lab.request() == 0, 'Explicit rearm failed')
            else: verify(lab.usb.check_descriptor()[0] & ACTIVE, 'Active callback did not rearm')
            clock = lab.instruction_clock.report()
            verify(lab.usb.receive(slot(0)), 'Recovered DCON descriptor rejected PCM')
            lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 0)
            lab.irq.service(instruction_limit=200000)
            verify(lab.cpu.mem_read(USB_RING, 192) == slot(0)[6:] and word(lab.cpu, PRODUCED) == 192,
                   'Post-skip IRQ did not preserve new PCM')
            reports[f'{latency},{stopped},{caller_mask}'] = {'handshake': lab.usb.skip_completions, 'clock': clock,
                                              'caller_primask_preserved': caller_mask,
                                              'stream_gate_stopped': stopped, 'recovered_pcm_bytes': 192}
    missing = SkipLab(image, dsp, skip_cycles=None)
    missing.instruction_clock.enabled = True
    initial = missing.irq.total_instructions
    try: missing.cancel()
    except RuntimeError as error:
        verify(('budget' in str(error).lower() or str(error) == 'Foreground FP execution did not reach its endpoint') and
               missing.irq.total_instructions - initial >= 200000 and
               0x26D02 <= missing.cpu.reg_read(UC_ARM_REG_PC) <= 0x26D74 and missing.usb.skip_pending is not None and
               not missing.completions, 'Missing skip completion failed for an unrelated reason')
        missing_report = {'bounded_failure': str(error), 'no_false_completion': True}
    else: raise RuntimeError('Missing skip acknowledgement falsely completed')
    print(json.dumps({'cases': reports, 'missing_handshake': missing_report,
                      'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
                      'bus_reset_or_enumeration_proven': False,
                      'input_sha256': {'stock': hashlib.sha256(image).hexdigest(), 'legacy_dsp': hashlib.sha256(dsp).hexdigest()}}, indent=2))


if __name__ == '__main__': main()
