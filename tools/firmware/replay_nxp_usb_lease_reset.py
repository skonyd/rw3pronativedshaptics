"""Exercise stock USB reset, the DMA-fed DSP and the compiled lease together."""
import argparse
import hashlib
import json
from pathlib import Path

from unicorn.arm_const import UC_ARM_REG_IPSR

from nxp_dsp_stream import META, StreamAudit, symbols
from nxp_foreground_clock import ForegroundInstructionClock
from nxp_mrt_model import MRT
from nxp_usb_audio_out import ACTIVE, word
from nxp_usb_audio_window import install as install_audio_window
from nxp_usb_bus_reset import BusResetUsb, RESET_CHANGE
from nxp_usb_i2s_timeline import UsbI2sTimeline
from replay_nxp_audio_lease import STATE, install_lease
from replay_nxp_dsp_stream import WindowLab, set_word
from replay_nxp_usb_arrivals import slot
from simulate_audio_haptics import RETURN, STOCK_SHA256, read_sensa_pwm, verify

STALL_LOOP = 0x7000


class ResettableAudio(BusResetUsb):
    def __init__(self, lab, *, priority):
        verify(priority == 0x60, 'Reset fixture requires the standard USB IRQ priority')
        super().__init__(lab)

    def receive(self, packet):
        if not word(self.cpu, self.descriptor) & ACTIVE:
            return False
        return super().receive(packet)


class ResetStreamLab(WindowLab):
    def check_mmio(self, cpu, access, address, size, value, data):
        if self.in_foreground and not cpu.reg_read(UC_ARM_REG_IPSR) and address in (
                MRT + 0x10, MRT + 0x18, MRT + 0x1C):
            verify(size == 4, 'Unexpected lease register access width')
            self.foreground_mmio[(access, address, size)] += 1
            return
        super().check_mmio(cpu, access, address, size, value, data)


def run_case(image, stream, lease, *, supervisor_enabled, stall_foreground):
    lab = ResetStreamLab(image, stream, candidate=True, budget=7, usb_factory=ResettableAudio)
    lab.initialize_adc()
    lab.drain()
    lab.wait_clock = lab.release_wait_clock = False
    install_audio_window(lab.cpu)
    set_word(lab.cpu, META + 84, 1)
    install_lease(lab, lease, enabled=supervisor_enabled)
    if stall_foreground:
        # Same bounded ARM countdown loop as the independent lease test.
        lab.cpu.mem_write(STALL_LOOP, bytes.fromhex('0138fdd17047'))

    packets = [slot(index) for index in range(48)]
    timeline = UsbI2sTimeline(lab, packets, limit_blocks=130)
    audit = StreamAudit(lab)
    deadline = timeline.origin + 44 * 96000 + 101
    reset = {}
    stall_start = None
    previous = lab.cal_clock.deliver

    def observe(cpu, pc):
        now = lab.timer.cycles
        if not reset and now >= deadline:
            verify(now - deadline <= 7 and word(cpu, STATE + 4) == int(supervisor_enabled)
                   and lab.values()[1] == 1, 'Reset missed the deadline or active DSP/lease state')
            reset.update(cycle=now - timeline.origin, active_publication=True,
                         usb_packets_before_reset=len(timeline.accepted),
                         pwm_at_reset=read_sensa_pwm(cpu, lab.registers))
            lab.usb.bus_reset()
        previous(cpu, pc)

    lab.cal_clock.deliver = observe
    clock = ForegroundInstructionClock(lab)
    clock.enabled = True
    for _ in range(5000):
        if stall_foreground and lab.timer.cycles >= deadline - 48000:
            if stall_start is None:
                stall_start = lab.timer.cycles - timeline.origin
                verify(lab.values()[1] == 1, 'Foreground stalled after output was already idle')
            lab.replay.call(STALL_LOOP, RETURN, 20000, instruction_limit=500000)
        else:
            lab.run()
        if lab.armed:
            lab.drain()
        if timeline.word_index == timeline.limit_blocks * 48:
            break
    clock.enabled = False

    verify(timeline.word_index == timeline.limit_blocks * 48 and timeline.next_usb == len(packets)
           and all(t['silent'] for t in timeline.transfers[-8:]),
           'Reset timeline did not finish or settle to headset silence')
    # Reset may discard USB PCM that was accepted but not yet selected by I2S.
    # The timeline's per-word oracle still checks every played byte and order.
    played = len(timeline.completed)
    ingestion = audit.report()
    verify(reset and not lab.usb.registers[0] & RESET_CHANGE and not lab.usb.asserted()
           and not word(lab.cpu, lab.usb.descriptor) & ACTIVE and not lab.irq.active and not lab.irq.frames,
           'Original USB reset did not acknowledge and disarm audio')
    accepted = len(timeline.accepted)
    before_reset = reset['usb_packets_before_reset']
    verify(before_reset == played == 44 and before_reset <= accepted <= before_reset + 1
           and ingestion['processed_pcm_blocks'] == played
           and ingestion['processed_pcm_sha256'] == hashlib.sha256(b''.join(timeline.completed)).hexdigest(),
           f'Reset did not preserve the played PCM prefix: USB {accepted}, FIFO {played}, '
           f'DSP {ingestion["processed_pcm_blocks"]}')
    stops = word(lab.cpu, STATE + 16)
    active_after_drain = stall_foreground and not supervisor_enabled
    verify(stops == int(stall_foreground and supervisor_enabled)
           and bool(lab.values()[1]) == active_after_drain,
           f'Unexpected reset/lease result: stops {stops}, active {lab.values()[1]}, '
           f'publications {lab.values()[5]}, silence {lab.values()[10]}')
    timing = {'accepted_packets': accepted, 'rejected_after_reset': len(packets) - accepted,
              'pcm_blocks_to_i2s': played, 'accepted_during_reset_discarded': accepted - played,
              'i2s_fifo_sha256': ingestion['processed_pcm_sha256'], 'last_eight_blocks_silent': True}
    return {'reset': reset, 'foreground_stall_cycle': stall_start, 'supervisor_enabled': supervisor_enabled,
            'supervisor_stops': stops, 'audio_active_after_drain': active_after_drain, 'timing': timing,
            'ingestion': ingestion, 'checked_irq_returns': lab.irq.checked_returns}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('stock', 'stream', 'elf', 'lease'):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    image, stream, elf, lease = (getattr(args, name).read_bytes() for name in ('stock', 'stream', 'elf', 'lease'))
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock firmware')
    symbols(elf, stream)
    running = run_case(image, stream, lease, supervisor_enabled=True, stall_foreground=False)
    active = run_case(image, stream, lease, supervisor_enabled=True, stall_foreground=True)
    control = run_case(image, stream, lease, supervisor_enabled=False, stall_foreground=True)
    verify(len({case['timing']['i2s_fifo_sha256'] for case in (running, active, control)}) == 1,
           'Stall or lease changed the headset PCM played through reset')
    print(json.dumps({'configured_audio_fixture': True, 'fresh_session_after_reset_verified': False,
                      'foreground_running': running, 'supervised_stall': active,
                      'unsupervised_stall_control': control}, indent=2))


if __name__ == '__main__':
    main()
