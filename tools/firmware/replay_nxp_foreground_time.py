"""Independent USB/DMA deadlines while original foreground publishes Sensa."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys

from unicorn.arm_const import UC_ARM_REG_PC, UC_ARM_REG_SP
from nxp_foreground_clock import ForegroundInstructionClock
from nxp_usb_i2s_timeline import UsbI2sTimeline
from nxp_usb_audio_out import word
from replay_nxp_usb_arrivals import UsbLab, PRODUCED, CONSUMED
from replay_nxp_clock import check_motor_trace
from replay_nxp_loop import LOOP_HEADER, check_isolated_trace
from simulate_audio_haptics import STOCK_SHA256, TAP_BUFFER, USB_RING, read_sensa_pwm, tone, verify


class ForegroundLab(UsbLab):
    def run(self, *, instruction_limit=1000000):
        # The older four-byte header slice allowed only 100 instructions,
        # including any newly pending IRQ. A real header-boundary interrupt
        # must finish under the same finite whole-iteration budget instead.
        verify(type(instruction_limit) is int and 0 < instruction_limit <= 1000000,
               'Foreground iteration requires a bounded instruction budget')
        if self.iterations in self.pin_changes: self.gpio.pins[113] = self.pin_changes[self.iterations]
        stack, initial = self.cpu.reg_read(UC_ARM_REG_SP), self.irq.total_instructions
        old_cal, old_delay = self.cal_clock.enabled, self.delay_clock.enabled
        self.in_foreground = self.cal_clock.enabled = self.delay_clock.enabled = True
        try:
            self.cpu.ctl_flush_tb()
            self.irq.execute(LOOP_HEADER, LOOP_HEADER + 4, instruction_limit=instruction_limit)
            remaining = instruction_limit - (self.irq.total_instructions - initial)
            verify(remaining > 0, 'Foreground header consumed the whole iteration budget')
            self.cpu.ctl_flush_tb()
            self.irq.execute(LOOP_HEADER + 4, LOOP_HEADER, instruction_limit=remaining)
        finally:
            self.in_foreground = False
            self.cal_clock.enabled, self.delay_clock.enabled = old_cal, old_delay
        verify(self.cpu.reg_read(UC_ARM_REG_PC) == LOOP_HEADER and self.cpu.reg_read(UC_ARM_REG_SP) == stack and
               self.cal_clock.active is None and self.delay_clock.active is None,
               'Timed foreground did not restore boundary/stack/wait ownership')
        self.iterations += 1

    def complete(self, channel):
        # Continuous clocks can assert timer/USB IRQs in this service batch.
        # Require the specific SPI callback and DMA acknowledgement, rather
        # than the older boundary harness's assumption of exactly one IRQ.
        verify(channel in self.shifted and channel in self.armed, 'Duplicate/unshifted SPI completion')
        before = len(self.driver_status)
        self.shifted.remove(channel); self.armed.remove(channel)
        self.dma.signal(a=1 << channel)
        verify(self.irq.service() >= 1 and not self.dma.asserted() and
               len(self.driver_status) == before + 1 and self.driver_status[-1][0] == channel,
               'Original specific SPI completion lost in shared IRQ batch')


def scene(image, dsp, *, candidate=True, enabled=True, parts=((80, 190), (110, 230))):
    lab = ForegroundLab(image, dsp, candidate=candidate, budget=7, pin_changes=((70, 0),))
    lab.drain()
    # Remove the older 125us-per-poll fixtures. Actual observed instructions,
    # including waiting and nested handlers, now advance time everywhere below.
    lab.wait_clock = lab.release_wait_clock = False
    lab.cpu.mem_write(TAP_BUFFER + 192, struct.pack('<I', int(candidate and enabled)))
    packets = [bytes((0x60, 0x23, i + 1, 0xC0, 0x81, 0)) + tone(i, parts) for i in range(48)]
    timeline = UsbI2sTimeline(lab, packets, limit_blocks=110)
    pwm, sample_deadlines = [], []
    deliver = lab.cal_clock.deliver
    def observed(cpu, pc):
        deliver(cpu, pc)
        deadline = timeline.origin + (len(pwm) + 1) * 24000
        if len(pwm) < 440 and lab.timer.cycles >= deadline:
            verify(lab.timer.cycles - deadline <= 7, 'PWM observation skipped its supplied deadline')
            pwm.append(read_sensa_pwm(cpu, lab.registers))
            sample_deadlines.append(lab.timer.cycles - timeline.origin)
    lab.cal_clock.deliver = observed
    clock = ForegroundInstructionClock(lab); clock.enabled = True
    for _ in range(1500):
        lab.run()
        if lab.armed: lab.drain()
        if timeline.word_index == 110 * 48: break
    clock.enabled = False
    result = timeline.report()
    accounting = clock.report()
    verify(len(pwm) == 440 and lab.iterations == lab.calls[0x2B538] and
           len(lab.rx_callbacks) == len(timeline.accepted) == 48 and
           word(lab.cpu, PRODUCED) == word(lab.cpu, CONSUMED) == 9216 and
           not lab.armed and not lab.shifted and not lab.irq.active and not lab.irq.frames and
           not lab.usb.asserted() and not lab.dma.asserted(), 'Foreground timeline did not complete and drain')
    values = lab.values()
    if candidate and enabled and any(parts):
        verify(values[5] == len(lab.observed_decodes) > 1 and values[10] >= 1 and values[1] == 0,
               'Active foreground did not independently decode and stop its own Sensa frames')
    else: verify(values[5] == 0 and not lab.observed_decodes, 'Inactive/silent foreground published unintended audio')
    return {**result, 'clock': accounting, 'iterations': lab.iterations,
            'sensa_decoded_frames': len(lab.observed_decodes), 'silence_frames': values[10],
            'checked_irq_returns': lab.irq.checked_returns, 'pwm_sample_deadlines': sample_deadlines,
            'pwm_sha256': hashlib.sha256(b''.join(struct.pack('<4I', *row) for row in pwm)).hexdigest(),
            'pwm_samples': len(pwm)}, pwm, bytes(lab.cpu.mem_read(USB_RING, 6144))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('dsp', type=Path)
    args = parser.parse_args(); image, dsp = args.stock.read_bytes(), args.dsp.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock image')
    reports, pair = {}, []
    for name, options in (('stock', {'candidate': False}), ('disabled', {'enabled': False}),
                          ('silent', {'parts': ((), ())}), ('stereo', {}),
                          ('left', {'parts': ((80, 190), ())}), ('right', {'parts': ((), (110, 230))})):
        print('Full foreground timing:', name, file=sys.stderr, flush=True)
        report, pwm, ring = scene(image, dsp, **options)
        if name in ('stock', 'disabled'): pair.append((report, pwm, ring))
        if name == 'disabled':
            verify(pair[0][1:] == pair[1][1:] and report['i2s_fifo_sha256'] == pair[0][0]['i2s_fifo_sha256'],
                   'Disabled foreground changed PCM ring or idle PWM')
        if name == 'silent': idle = pwm
        if name == 'stereo': check_motor_trace(pwm, idle)
        if name in ('left', 'right'): check_isolated_trace(pwm, idle, int(name == 'right'))
        reports[name] = report
    print(json.dumps({'scenes': reports, 'stock_disabled_pcm_ring_pwm_match': True,
                      'active_palms_opposite_channel_and_trigger_isolation_final_drain_checked': True,
                      'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
                      'independent_elapsed_time_motor_stop_proven': False,
                      'input_sha256': {'stock': hashlib.sha256(image).hexdigest(), 'dsp': hashlib.sha256(dsp).hexdigest()}}, indent=2))


if __name__ == '__main__': main()
