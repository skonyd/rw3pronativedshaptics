"""Independent queue-input and fixed-point DSP oracle, not physical fidelity."""
import hashlib
import struct

from unicorn import UC_HOOK_CODE, UC_HOOK_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_R1, UC_ARM_REG_R2, UC_ARM_REG_R3, UC_ARM_REG_IPSR
from unicorn.arm_const import UC_ARM_REG_PRIMASK
from nxp_usb_audio_out import word
from simulate_audio_haptics import DSP, TAP, TAP_BUFFER, STATE, LEVELS, ZERO, DMA_SUBMIT, verify

META, DATA, CAPACITY, ENTRY_BYTES = 0x20021400, 0x20022000, 32, 200
FIELDS = ('head', 'tail', 'attempts', 'accepted', 'processed', 'overflow', 'flushed', 'disabled',
          'invalid', 'stale', 'fault', 'accepted_pcm', 'processed_pcm', 'flushed_pcm', 'peak', 'last_tick',
          'live_levels', 'snapshot_tick', 'snapshot_source', 'generation', 'snapshot_generation',
          'usb_window', 'window_errors', 'window_count')


def metadata(cpu): return dict(zip(FIELDS, struct.unpack('<24I', cpu.mem_read(META, 96))))


def symbols(elf, binary, *, fixed_abi=True):
    verify(len(elf) >= 52, 'Truncated stream ELF')
    h = struct.unpack_from('<16sHHIIIIIHHHHHH', elf)
    verify(h[0][:7] == b'\x7fELF\1\1\1' and h[1:4] == (2, 40, 1) and
           h[4] == DSP | 1 and h[11] == 40 and 0 < h[12] < 128 and
           h[6] + h[12] * 40 <= len(elf), 'Unsupported stream ELF envelope')
    sections = [struct.unpack_from('<10I', elf, h[6] + i * 40) for i in range(h[12])]
    found, matched = {}, 0
    for section in sections:
        if section[1] == 1 and section[3] == DSP:
            verify(elf[section[4]:section[4] + section[5]] == binary, 'ELF text does not match replay binary')
            matched += 1
        if section[1] != 2: continue
        verify(section[9] == 16 and section[5] % 16 == 0 and section[5] <= 65536 and
               section[4] + section[5] <= len(elf) and section[6] < len(sections), 'Invalid symbol table')
        strings = sections[section[6]]
        verify(strings[1] == 3 and strings[4] + strings[5] <= len(elf), 'Invalid symbol string table')
        names = elf[strings[4]:strings[4] + strings[5]]
        for offset in range(section[4], section[4] + section[5], 16):
            name, address, size, info, _, index = struct.unpack_from('<IIIBBH', elf, offset)
            verify(name < len(names), 'Symbol name outside string table')
            if info & 15 != 2: continue
            end = names.find(b'\0', name)
            verify(end >= name and index != 0, 'Undefined function or unterminated symbol')
            label = names[name:end].decode('ascii')
            verify(label not in found and DSP <= (address & ~1) < DSP + len(binary) and
                   (address & ~1) + size <= DSP + len(binary), 'Function outside replay module')
            found[label] = address & ~1
    fixed_offsets = (
        ('audio_haptics_step', 0), ('audio_haptics_tap', 0x800), ('audio_haptics_replay_worker', 0x900),
        ('audio_haptics_foreground', 0xA00), ('audio_haptics_boot', 0xB00),
        ('audio_haptics_publish_foreground', 0xC00), ('audio_haptics_encode_frame', 0x1000),
        ('audio_haptics_game_notice', 0x1800))
    verify(matched == 1 and found.get('audio_haptics_step') == DSP and
           all(name in found for name, _ in fixed_offsets) and
           (not fixed_abi or all(found[name] == DSP + offset for name, offset in fixed_offsets)) and
        all(name in found for name in ('audio_haptics_stream_enqueue', 'audio_haptics_stream_enqueue_only',
                                      'audio_haptics_stream_flush', 'audio_haptics_stream_worker', 'audio_haptics_stream_snapshot')),
        'Missing or relocated stream ABI symbols')
    return found


class FixedPointOracle:
    def __init__(self): self.reset()
    def reset(self):
        self.slow, self.fast, self.envelopes, self.levels = [0, 0], [0, 0], [[0, 0], [0, 0]], [0] * 4
    @staticmethod
    def divide(value, divisor): return value // divisor if value >= 0 else -((-value) // divisor)
    def step(self, pcm, active):
        if not active: self.reset(); return
        samples = struct.unpack('<96h', pcm); sums = [[0, 0], [0, 0]]
        for i in range(48):
            for side in (0, 1):
                value = samples[i * 2 + side] * 256
                self.slow[side] += self.divide(value - self.slow[side], 128)
                self.fast[side] += self.divide(value - self.fast[side], 32)
                sums[side][0] += abs(self.divide(self.slow[side], 256))
                sums[side][1] += abs(self.divide(self.fast[side] - self.slow[side], 256))
        for side in (0, 1):
            for band in (0, 1):
                value = sums[side][band] // 48; previous = self.envelopes[side][band]
                envelope = value if value >= previous else (7 * previous + value) // 8
                self.envelopes[side][band] = envelope
                self.levels[side * 2 + band] = min(63, max(0, envelope - 96) // 192)
    def check(self, cpu, output=LEVELS):
        expected = struct.pack('<4i4I', *self.slow, *self.fast, *self.envelopes[0], *self.envelopes[1])
        verify(cpu.mem_read(STATE, 32) == expected and cpu.mem_read(output, 4) == bytes(self.levels),
               'Compiled DSP state/output differs from independent per-sample integer oracle')


class StreamAudit:
    def __init__(self, lab):
        self.lab, self.cpu = lab, lab.cpu
        self.taps, self.processed = [], []
        self.current = None; self.oracle = FixedPointOracle()
        self.tap_start, self.tap_durations = None, []
        self.cpu.hook_add(UC_HOOK_CODE, self.tap, begin=TAP, end=TAP)
        self.cpu.hook_add(UC_HOOK_CODE, self.dsp, begin=DSP, end=DSP)
        self.cpu.hook_add(UC_HOOK_MEM_WRITE, self.tail, begin=META + 4, end=META + 7)
        self.cpu.hook_add(UC_HOOK_CODE, self.submitted, begin=DMA_SUBMIT, end=DMA_SUBMIT)
    def repeated(self):
        irq = self.lab.irq
        return irq.context_restart or (irq.servicing and irq.preempt is not None) or (not irq.servicing and irq.foreground_irq)
    def tap(self, cpu, pc, size, data):
        if self.repeated(): return
        source, count = cpu.reg_read(UC_ARM_REG_R2), cpu.reg_read(UC_ARM_REG_R3)
        verify(count == 192, 'Unexpected continuous TX size')
        verify(self.tap_start is None, 'Nested/repeated tap before original enqueue')
        self.tap_start = self.lab.timer.cycles
        self.taps.append((source, bytes(cpu.mem_read(source, count))))
    def submitted(self, cpu, pc, size, data):
        if self.repeated() or self.tap_start is None: return
        verify(cpu.reg_read(UC_ARM_REG_R2) == self.taps[-1][0] and cpu.reg_read(UC_ARM_REG_R3) == 192,
               'Tap did not resume the original I2S enqueue arguments')
        self.tap_durations.append(self.lab.timer.cycles - self.tap_start); self.tap_start = None
    def dsp(self, cpu, pc, size, data):
        if self.repeated(): return
        pointer, active = cpu.reg_read(UC_ARM_REG_R1), cpu.reg_read(UC_ARM_REG_R2)
        if not DATA + 8 <= pointer < DATA + CAPACITY * ENTRY_BYTES:
            verify(pointer == TAP_BUFFER and active == 0, 'Untracked DSP input outside stream queue')
            self.oracle.reset(); return
        index, remainder = divmod(pointer - DATA - 8, ENTRY_BYTES)
        verify(remainder == 0 and index == word(cpu, META + 4) % CAPACITY and self.current is None,
               'DSP processed a non-tail or in-flight queue slot')
        verify(cpu.reg_read(UC_ARM_REG_IPSR) == 17, 'Continuous DSP input was processed outside original DMA IRQ1')
        source = word(cpu, pointer - 8); payload = bytes(cpu.mem_read(pointer, 192))
        verify(active == int(source != ZERO), 'Wrong queued DSP active gate')
        output = cpu.reg_read(UC_ARM_REG_R3)
        verify(output == META + 64, 'Stream DSP wrote directly to the foreground snapshot')
        self.current = (word(cpu, META + 4), pointer, source, payload, output)
        self.oracle.step(payload, active)
    def tail(self, cpu, access, address, size, value, data):
        verify(size == 4, 'Non-atomic queue tail')
        if self.current is None: return  # Explicit control flush, separately accounted.
        previous, pointer, source, payload, output = self.current
        verify(value == (previous + 1) & 0xFFFFFFFF and cpu.mem_read(pointer, 192) == payload,
               'Producer overwrote an unread/in-flight DSP payload')
        self.oracle.check(cpu, output)
        self.processed.append((source, payload)); self.current = None
    def report(self):
        q = metadata(self.cpu); pending = (q['head'] - q['tail']) & 0xFFFFFFFF
        verify(pending <= CAPACITY and q['attempts'] == q['accepted'] + q['overflow'] + q['disabled'] + q['invalid'] and
               q['accepted'] == q['processed'] + q['flushed'] + pending and q['processed'] == len(self.processed),
               'Queue accounting omitted accepted/dropped/processed data')
        selected = [payload for source, payload in self.taps if source != ZERO]
        processed = [payload for source, payload in self.processed if source != ZERO]
        verify(selected == processed and len(processed) == q['processed_pcm'] == q['accepted_pcm'] and
               q['overflow'] == q['flushed'] == q['invalid'] == q['stale'] == 0 and self.current is None,
               f'Nominal stream skipped/replayed PCM: selected={len(selected)} processed={len(processed)} metadata={q}')
        return {**q, 'pending_entries': pending, 'source_pcm_blocks': len(selected),
                'processed_pcm_blocks': len(processed), 'source_pcm_sha256': hashlib.sha256(b''.join(selected)).hexdigest(),
                'processed_pcm_sha256': hashlib.sha256(b''.join(processed)).hexdigest(),
                'per_block_payload_filter_state_and_levels_checked': True,
                'tap_to_original_enqueue_bus_cycles_max': max(self.tap_durations),
                'tap_duration_samples': len(self.tap_durations),
                'all_observed_taps_within_supplied_1ms_budget': max(self.tap_durations) < 96000,
                'physical_isr_budget_proven': False}


class StreamGateAudit:
    """Check every gate's own restoration, allowing unrelated later NVIC work."""
    def __init__(self, lab):
        self.lab, self.token, self.completed = lab, None, 0
        self.previous_usb_mask = lab.usb.registers[0x24]
        lab.cpu.hook_add(UC_HOOK_MEM_WRITE, self.write, begin=0x40084024, end=0x40084027)
        lab.cpu.hook_add(UC_HOOK_CODE, self.step)
    def write(self, cpu, access, address, size, value, data):
        verify(size == 4, 'Nonword USB mask transition')
        if value == 1 << 6 and self.token is None:
            verify(self.previous_usb_mask != value and cpu.reg_read(UC_ARM_REG_PRIMASK) == 1,
                   'Audio window opened without atomic setup')
            self.token = {'enable': self.lab.irq.enabled, 'usb_mask': self.previous_usb_mask, 'restoring': False}
        elif self.token is not None and value == self.token['usb_mask']:
            self.token['restoring'] = True
        self.previous_usb_mask = value
    def step(self, cpu, pc, size, data):
        if self.token is not None and self.token['restoring'] and not cpu.reg_read(UC_ARM_REG_PRIMASK):
            verify(self.lab.irq.enabled == self.token['enable'] and
                   self.lab.usb.registers[0x24] == self.token['usb_mask'], 'Gate changed its caller interrupt masks')
            self.completed += 1; self.token = None
    def report(self):
        verify(self.token is None and self.completed == metadata(self.lab.cpu)['window_count'] > 0,
               'An audio data window failed to restore or finish')
        return {'windows_checked': self.completed, 'every_window_restored_its_own_nvic_and_usb_masks': True}
