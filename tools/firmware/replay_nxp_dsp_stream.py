"""Queue-backed DSP input: actual Cortex-M4 code, independent byte/math oracles."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys

from unicorn.arm_const import (UC_ARM_REG_PRIMASK, UC_ARM_REG_R0, UC_ARM_REG_R1, UC_ARM_REG_R2,
    UC_ARM_REG_R3, UC_ARM_REG_R4, UC_ARM_REG_R5, UC_ARM_REG_R6, UC_ARM_REG_R7, UC_ARM_REG_R8,
    UC_ARM_REG_R9, UC_ARM_REG_R10, UC_ARM_REG_R11, UC_ARM_REG_R12, UC_ARM_REG_XPSR, UC_ARM_REG_IPSR)
import replay_nxp_foreground_time as foreground
from nxp_dsp_stream import META, DATA, CAPACITY, ENTRY_BYTES, StreamAudit, StreamGateAudit, FixedPointOracle, metadata, symbols
from nxp_usb_i2s_timeline import UsbI2sTimeline
from nxp_foreground_clock import ForegroundInstructionClock
from nxp_usb_audio_out import word, USB, UsbAudioOut
from nxp_usb_audio_window import install as install_audio_window
from replay_nxp_clock import check_motor_trace
from replay_nxp_loop import check_isolated_trace
from replay_nxp_publication import Lab as PublicationLab, expected_frame, STOCK_FRAME
from emulate_decoder import DECODER
from simulate_audio_haptics import (Replay, DSP, TAP, TAP_ENABLE, TAP_READY, STATE, LEVELS,
    USB_RING, ZERO, DMA_SUBMIT, RETURN, CANDIDATE_BOOT, STOCK_MAIN, PUBLICATION, STOCK_SHA256, tone, read_sensa_pwm, verify)


def set_word(cpu, address, value): cpu.mem_write(address, struct.pack('<I', value))


def primitive_cases(image, binary, api):
    def fresh():
        replay = Replay(image, binary)
        set_word(replay.cpu, TAP_ENABLE, 1)
        replay.cpu.mem_write(DATA - 16, b'\xA5' * 16)
        replay.cpu.mem_write(DATA + CAPACITY * ENTRY_BYTES, b'\x5A' * 16)
        return replay
    def enqueue(replay, i, *, size=192, source=None):
        source = USB_RING + i % 32 * 192 if source is None else source
        pcm = tone(i, ((80, 190), (110, 230)))
        if USB_RING <= source < USB_RING + 6144: replay.cpu.mem_write(source, pcm)
        replay.call(api['audio_haptics_stream_enqueue_only'], RETURN, source, size)
        return pcm
    def worker(replay): replay.call(api['audio_haptics_stream_worker'], RETURN, instruction_limit=100000)
    reports = {}
    replay = fresh(); cpu = replay.cpu
    source = [enqueue(replay, i) for i in range(32)]
    verify(metadata(cpu)['head'] == 32 and metadata(cpu)['peak'] == 32 and word(cpu, TAP_READY) == 1,
           'Queue did not accept its exact capacity')
    copied = bytes(cpu.mem_read(DATA, 6400))
    enqueue(replay, 32)
    verify(cpu.mem_read(DATA, 6400) == copied and metadata(cpu)['overflow'] == 1 and metadata(cpu)['fault'] == 1,
           'Overflow silently overwrote unread payload')
    worker(replay); q = metadata(cpu)
    verify(q['head'] == q['tail'] == q['accepted'] == q['flushed'] == q['flushed_pcm'] == 32 and
           q['processed'] == q['fault'] == 0 and cpu.mem_read(LEVELS, 4) == bytes(4),
           'Overflow recovery replayed old data instead of flushing and silencing')
    fresh_pcm = enqueue(replay, 33); worker(replay)
    oracle = FixedPointOracle(); oracle.step(fresh_pcm, True); oracle.check(cpu, META + 64)
    verify(metadata(cpu)['processed_pcm'] == 1, 'Fresh input did not recover after overflow')
    reports['overflow_and_fresh_recovery'] = metadata(cpu)

    replay = fresh(); cpu = replay.cpu; oracle = FixedPointOracle()
    set_word(cpu, META, 0xFFFFFFF0); set_word(cpu, META + 4, 0xFFFFFFF0)
    for group in range(8):
        block = [enqueue(replay, group * 8 + j) for j in range(8)]
        for pcm in block: oracle.step(pcm, True)
        worker(replay); oracle.check(cpu, META + 64)
    q = metadata(cpu)
    verify(q['head'] == q['tail'] == 48 and q['accepted'] == q['processed'] == q['processed_pcm'] == 64 and
           q['overflow'] == q['flushed'] == 0 and cpu.mem_read(DATA - 16, 16) == b'\xA5' * 16 and
           cpu.mem_read(DATA + 6400, 16) == b'\x5A' * 16, 'Queue wrap, batch bound, oracle or canary differs')
    reports['sequence_wrap_and_64_block_oracle'] = q

    for age in (249, 250):
        replay = fresh(); cpu = replay.cpu
        set_word(cpu, 0x200139F4, 0xFFFFFFF0); pcm = enqueue(replay, 0)
        set_word(cpu, 0x200139F4, (0xFFFFFFF0 + age) & 0xFFFFFFFF); worker(replay)
        q = metadata(cpu)
        verify(q['stale'] == q['flushed'] == int(age == 250) and q['processed'] == int(age == 249),
               'Queued age boundary/wrap was accepted as fresh incorrectly')
        oracle = FixedPointOracle(); oracle.step(pcm, age == 249); oracle.check(cpu, META + 64)
        reports['age_' + str(age)] = q

    for mask in (0, 1):
        replay = fresh(); cpu = replay.cpu
        for i in range(4): enqueue(replay, i)
        set_word(cpu, TAP_ENABLE, 0); cpu.reg_write(UC_ARM_REG_PRIMASK, mask)
        worker(replay)
        verify(cpu.reg_read(UC_ARM_REG_PRIMASK) == mask and metadata(cpu)['flushed_pcm'] == 4 and
               metadata(cpu)['processed'] == 0 and cpu.mem_read(LEVELS, 4) == bytes(4),
               'Disable did not flush/zero while preserving caller mask')
        enqueue(replay, 4)
        verify(metadata(cpu)['disabled'] == 1 and word(cpu, TAP_READY) == 0, 'Disabled producer accepted data')
        set_word(cpu, TAP_ENABLE, 1); pcm = enqueue(replay, 5); worker(replay)
        oracle = FixedPointOracle(); oracle.step(pcm, True); oracle.check(cpu, META + 64)
        reports['disable_reenable_mask_' + str(mask)] = metadata(cpu)

    invalid = []
    for name, size, address in (('short', 191, USB_RING), ('long', 193, USB_RING), ('empty', 0, USB_RING),
                                ('bad_pointer', 192, 0xDEADBEEF), ('misaligned', 192, USB_RING + 2)):
        replay = fresh(); before = bytes(replay.cpu.mem_read(DATA, 6400))
        enqueue(replay, 0, size=size, source=address)
        q = metadata(replay.cpu)
        verify(q['invalid'] == q['fault'] == 1 and q['accepted'] == 0 and
               replay.cpu.mem_read(DATA, 6400) == before, 'Invalid producer input read/wrote payload memory')
        invalid.append(name)
    reports['invalid_inputs_rejected_without_payload_access'] = invalid

    replay = fresh(); cpu = replay.cpu
    registers = (UC_ARM_REG_R0, UC_ARM_REG_R1, UC_ARM_REG_R2, UC_ARM_REG_R3, UC_ARM_REG_R4, UC_ARM_REG_R5,
                 UC_ARM_REG_R6, UC_ARM_REG_R7, UC_ARM_REG_R8, UC_ARM_REG_R9, UC_ARM_REG_R10, UC_ARM_REG_R11, UC_ARM_REG_R12)
    original = [0x11000000 + i * 0x010101 for i in range(13)]
    original[2:4] = [USB_RING, 192]
    for reg, value in zip(registers, original): cpu.reg_write(reg, value)
    cpu.reg_write(UC_ARM_REG_XPSR, 0xA9000000)
    before_flags = cpu.reg_read(UC_ARM_REG_XPSR) & 0xF8000000
    replay.call(TAP, DMA_SUBMIT, *original[:4])
    verify([cpu.reg_read(reg) for reg in registers] == original and
           cpu.reg_read(UC_ARM_REG_XPSR) & 0xF8000000 == before_flags,
           'C producer trampoline corrupted caller registers or APSR')
    reports['tap_all_volatile_registers_and_flags_preserved'] = True

    for fill in (b'\xA5', b'\x5A'):
        replay = fresh(); cpu = replay.cpu
        for address, count in ((META, 96), (DATA, 6400), (STATE, 32), (LEVELS, 4), (0x20024000, 204), (PUBLICATION, 128)):
            cpu.mem_write(address, fill * count)
        replay.call(CANDIDATE_BOOT, STOCK_MAIN)
        verify(all(cpu.mem_read(address, count) == bytes(count) for address, count in
                   ((META, 96), (DATA, 6400), (STATE, 32), (LEVELS, 4), (0x20024000, 204), (PUBLICATION, 128))),
               'Private boot initializer retained old queue/data/control state')
    reports['private_initializer_dirty_patterns'] = 2
    return reports


def publication_cases(image, binary, api):
    def fresh():
        lab = PublicationLab(image, binary)
        set_word(lab.cpu, TAP_ENABLE, 1); set_word(lab.cpu, 0x200139F4, 100)
        return lab
    def feed(lab, i, *, backlog=False):
        address = USB_RING + i % 32 * 192
        lab.cpu.mem_write(address, tone(i, ((80, 190), (110, 230))))
        name = 'audio_haptics_stream_enqueue_only' if backlog else 'audio_haptics_stream_enqueue'
        lab.replay.call(api[name], RETURN, address, 192)
    results = {}
    lab = fresh(); feed(lab, 0); lab.run(100)
    verify(lab.values()[1] == lab.values()[5] == 1, 'Queued publication positive control silent')
    feed(lab, 1, backlog=True); feed(lab, 2, backlog=True); lab.set_word(4, 1); lab.run(101)
    verify(metadata(lab.cpu)['flushed_pcm'] == 2 and lab.values()[1] == 0 and word(lab.cpu, TAP_READY) == 0,
           'Rearm retained old queued PCM')
    lab.run(102); verify(lab.values()[5] == 1, 'Rearm replayed queued audio without a fresh producer')
    feed(lab, 3); lab.run(113)
    verify(lab.values()[5] == 2 and lab.values()[1] == 1, 'Rearm did not accept fresh PCM')
    results['rearm_flush_and_fresh_only_restart'] = metadata(lab.cpu)

    lab = fresh(); feed(lab, 0, backlog=True); feed(lab, 1, backlog=True)
    game = lab.packet(); lab.send(100); lab.run(100)
    verify(metadata(lab.cpu)['flushed_pcm'] == 2 and metadata(lab.cpu)['processed_pcm'] == 0 and
           lab.values()[2] == 1 and lab.values()[5] == 0 and lab.observed_decodes[-1] == game,
           'Game ownership was replaced by queued audio')
    results['original_game_packet_priority_and_queue_flush'] = metadata(lab.cpu)

    lab = fresh(); feed(lab, 0); lab.run(100)
    feed(lab, 1, backlog=True); feed(lab, 2, backlog=True); set_word(lab.cpu, TAP_ENABLE, 0)
    lab.cpu.mem_write(0x20000EC4, b'\1'); lab.run(101)
    verify(metadata(lab.cpu)['flushed_pcm'] == 2 and lab.values()[10] == 0 and lab.values()[1] == 1,
           'Busy decoder falsely reported a completed output stop')
    lab.cpu.mem_write(0x20000EC4, b'\0'); lab.run(102)
    verify(lab.values()[10] == 1 and lab.values()[1] == 0, 'Deferred stop never completed after busy cleared')
    results['disable_flush_and_explicitly_deferred_stop'] = metadata(lab.cpu)

    lab = fresh(); feed(lab, 0); lab.run(100)
    lab.replay.call(api['audio_haptics_stream_enqueue_only'], RETURN, 0xDEADBEEF, 192)
    verify(word(lab.cpu, TAP_READY) == 0 and metadata(lab.cpu)['fault'] == 1, 'Missing empty-queue fault control')
    lab.run(101)
    verify(lab.values()[10] == 1 and lab.values()[1] == 0 and metadata(lab.cpu)['fault'] == 0,
           'Empty-queue fault waited for fresh input or stale timeout instead of stopping')
    results['empty_queue_fault_wakes_publisher_and_stops'] = metadata(lab.cpu)
    return results


class WindowLab(foreground.ForegroundLab):
    def observe(self, cpu, pc, size, data):
        if pc == DECODER['xbox'] and not cpu.reg_read(UC_ARM_REG_PRIMASK):
            verify(word(cpu, META + 84) == 1 and self.irq.enabled == (1 << 28 | 1 << 1) and
                   self.usb.registers[0x24] == 1 << 6,
                   'Decoder was exposed to a timer, game producer or unfiltered USB source')
            frame = bytes(cpu.mem_read(STOCK_FRAME, 64))
            if not self.values()[2]:
                verify(frame == expected_frame(bytes(cpu.mem_read(LEVELS, 4))).ljust(64, b'\0'),
                       'Audio-window frame differs from the independent encoder oracle')
            elif self.accepted_game_buffers:
                verify(frame == self.accepted_game_buffers[-1], 'Audio window changed a game frame')
            self.observed_decodes.append(frame)
            self.masked_current = 0
            return
        super().observe(cpu, pc, size, data)

    def check_mmio(self, cpu, access, address, size, value, data):
        if self.in_foreground and not cpu.reg_read(UC_ARM_REG_IPSR) and address == USB + 0x24:
            UsbAudioOut.validate(access, address, size)
            self.foreground_mmio[(access, address, size)] += 1
            return
        super().check_mmio(cpu, access, address, size, value, data)


class SustainedTimeline(UsbI2sTimeline):
    """Extend only the bounded host input/deadline count, before any execution.

    The original descriptor/IRQ/word-transfer engine is retained unchanged.
    Earlier stages keep their own 64-slot/180-block input bounds.
    """
    def __init__(self, lab, packets, blocks):
        verify(type(blocks) is int and 48 <= len(packets) <= 256 and len(packets) + 48 <= blocks <= 400 and
               all(isinstance(p, bytes) and len(p) == 198 for p in packets), 'Unbounded sustained stream')
        super().__init__(lab, packets[:64], limit_blocks=180)
        self.packets, self.limit_blocks = packets, blocks
        self.arrivals = [(self.origin + 503 + i * 96000, packet) for i, packet in enumerate(packets)]
        self.schedule['i2s_blocks'] = blocks


def stream_scene(image, binary, *, count=48, parts=((80, 190), (110, 230))):
    lab = WindowLab(image, binary, candidate=True, budget=7, pin_changes=())
    # Longer scenes reach the periodic B reader. Execute real startup instead
    # of inheriting the earlier <125ms fixture's powered-down ADC boundary.
    lab.initialize_adc()
    verify(not lab.adc.calibration_required and not lab.adc.busy, 'Original ADC startup did not finish')
    lab.drain(); lab.wait_clock = lab.release_wait_clock = False
    irq_patch = install_audio_window(lab.cpu)
    set_word(lab.cpu, META + 84, 1)
    set_word(lab.cpu, TAP_ENABLE, 1)
    packets = [bytes((0x60, 0x23, i % 255 + 1, 0xC0, 0x81, 0)) + tone(i, parts) for i in range(count)]
    blocks = count + 80
    timeline = SustainedTimeline(lab, packets, blocks)
    # All cases get the same time-based GPIO input, instead of iteration70.
    pwm, delivered = [], []
    previous = lab.cal_clock.deliver
    def observe(cpu, pc):
        previous(cpu, pc)
        now = lab.timer.cycles - timeline.origin
        if not delivered and now >= 70 * 96000:
            verify(now - 70 * 96000 <= 7, 'GPIO input missed its supplied deadline')
            lab.gpio.pins[113] = 0; delivered.append(now)
        if len(pwm) < blocks * 4 and now >= (len(pwm) + 1) * 24000:
            verify(now - (len(pwm) + 1) * 24000 <= 7, 'PWM deadline skipped')
            pwm.append(read_sensa_pwm(cpu, lab.registers))
    lab.cal_clock.deliver = observe
    audit = StreamAudit(lab); gate_audit = StreamGateAudit(lab)
    clock = ForegroundInstructionClock(lab); clock.enabled = True
    for _ in range(5000):
        lab.run()
        if lab.armed: lab.drain()
        if timeline.word_index == blocks * 48: break
    clock.enabled = False
    gates = gate_audit.report()
    timing, ingestion = timeline.report(), audit.report()
    verify(ingestion['window_errors'] == 0 and ingestion['window_count'] > 0,
           'Configured audio interrupt window failed or silently fell back')
    verify(len(timeline.accepted) == ingestion['processed_pcm_blocks'] == count and
           len(lab.rx_callbacks) == count and len(pwm) == blocks * 4 and len(delivered) == 1 and
           not lab.armed and not lab.shifted and not lab.irq.active and not lab.irq.frames,
           f'Continuous stream incomplete: accepted={len(timeline.accepted)} processed={ingestion["processed_pcm_blocks"]} '
           f'expected={count} callbacks={len(lab.rx_callbacks)} pwm={len(pwm)}/{blocks*4} gpio={len(delivered)} '
           f'armed={lab.armed} shifted={lab.shifted} irq={lab.irq.active} frames={len(lab.irq.frames)}')
    if any(parts): verify(lab.values()[10] >= 1 and lab.values()[1] == 0, 'Stream failed to relinquish audio and stop')
    return {'timing': timing, 'clock': clock.report(), 'ingestion': ingestion,
            'iterations': lab.iterations, 'pwm_samples': len(pwm), 'gpio_cycle': delivered[0],
            'decoded_sensa_frames': len(lab.observed_decodes), 'checked_irq_returns': lab.irq.checked_returns,
            'usb_irq_acknowledgement_patch': irq_patch, 'gates': gates}, pwm


def continuous_cases(image, binary):
    reports = {}
    for name, parts, count in (('silent', ((), ()), 48), ('stereo', ((80, 190), (110, 230)), 48),
                               ('left', ((80, 190), ()), 48), ('right', ((), (110, 230)), 48),
                               ('sustained_stereo', ((80, 190), (110, 230)), 256)):
        print('Queue DSP stream:', name, file=sys.stderr, flush=True)
        report, pwm = stream_scene(image, binary, count=count, parts=parts)
        if name == 'silent': idle = pwm
        elif name == 'stereo': check_motor_trace(pwm, idle)
        elif name in ('left', 'right'): check_isolated_trace(pwm, idle, int(name == 'right'))
        else:
            verify(any(row[0] != idle[0][0] for row in pwm) and any(row[1] != idle[0][1] for row in pwm) and
                   all(row[2:] == (0, 0) for row in pwm) and pwm[-8:] == idle[-8:], 'Sustained stereo did not activate/isolate/drain')
        reports[name] = report
    return reports


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stock', type=Path); parser.add_argument('binary', type=Path); parser.add_argument('elf', type=Path)
    parser.add_argument('--primitives-only', action='store_true')
    args = parser.parse_args(); image, binary, elf = args.stock.read_bytes(), args.binary.read_bytes(), args.elf.read_bytes()
    verify(hashlib.sha256(image).hexdigest() == STOCK_SHA256, 'Unexpected stock firmware')
    api = symbols(elf, binary)
    report = {'primitive': primitive_cases(image, binary, api), 'publication': publication_cases(image, binary, api), 'symbols': api,
              'whole_device_equivalence_proven': False, 'flashable_candidate_ready': False,
              'independent_elapsed_time_motor_stop_proven': False, 'primitives_only': args.primitives_only,
              'input_sha256': {'stock': hashlib.sha256(image).hexdigest(), 'stream_dsp': hashlib.sha256(binary).hexdigest(),
                               'stream_elf': hashlib.sha256(elf).hexdigest()}}
    if not args.primitives_only: report['continuous'] = continuous_cases(image, binary)
    print(json.dumps(report, indent=2))


if __name__ == '__main__': main()
