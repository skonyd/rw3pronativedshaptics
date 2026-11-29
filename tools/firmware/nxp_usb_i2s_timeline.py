"""Independent supplied USB arrivals and 48 kHz DMA word deadlines.

Peripheral events run at observed instruction boundaries while existing
wait clocks advance. This is not measured silicon/bus/codec timing.
"""
import hashlib
import struct

from nxp_usb_audio_out import USB_IRQ, word
from simulate_audio_haptics import USB_RING, ZERO, verify


class UsbI2sTimeline:
    def __init__(self, lab, packets, *, phase=503, usb_period=96000, pause_after=None, pause_cycles=0,
                 mask_usb=None, limit_blocks=140):
        verify(type(phase) is int and 0 < phase < 96000 and type(usb_period) is int and usb_period >= 96000,
               'USB timeline requires an explicit positive phase/period')
        verify(isinstance(packets, list) and 17 <= len(packets) <= 64 and
               all(isinstance(p, bytes) and len(p) == 198 for p in packets), 'Unsupported bounded USB packet sequence')
        verify((pause_after is None and pause_cycles == 0) or
               (type(pause_after) is int and 0 < pause_after < len(packets) and
                type(pause_cycles) is int and pause_cycles > 0), 'Invalid USB pause')
        verify(mask_usb is None or isinstance(mask_usb, tuple) and len(mask_usb) == 2 and
               all(type(n) is int for n in mask_usb) and 0 < mask_usb[0] < mask_usb[1], 'Invalid USB IRQ mask interval')
        verify(type(limit_blocks) is int and len(packets) < limit_blocks <= 180, 'Unbounded I2S timeline')
        verify(lab.timer.clock_hz == 96000000 and word(lab.cpu, 0x40082000) == 1 and
               lab.dma_enabled & (1 << 13), 'I2S pacing requires the explicit 96 MHz/enabled-DMA fixture')
        self.lab, self.cpu, self.packets = lab, lab.cpu, packets
        self.schedule = {'usb_phase_bus_cycles': phase, 'usb_period_bus_cycles': usb_period,
                         'pause_after_packet_count': pause_after, 'pause_bus_cycles': pause_cycles,
                         'usb_irq_mask_interval_bus_cycles': list(mask_usb) if mask_usb else None,
                         'i2s_blocks': limit_blocks}
        self.origin = lab.timer.cycles
        self.arrivals = [(self.origin + phase + i * usb_period +
                          (pause_cycles if pause_after is not None and i >= pause_after else 0), p)
                         for i, p in enumerate(packets)]
        self.mask_events = ([] if mask_usb is None else
                            [(self.origin + mask_usb[0], False), (self.origin + mask_usb[1], True)])
        self.masked, self.next_usb, self.mask_index = False, 0, 0
        self.next_word, self.word_index, self.limit_blocks = self.origin + 2000, 0, limit_blocks
        self.address = word(self.cpu, 0x40082008) + 13 * 16
        verify(self.address == 0x2000B0D0, 'Unexpected original I2S descriptor base')
        self.active, self.buffer = None, bytearray()
        self.accepted, self.completed, self.transfers, self.deadlines = [], [], [], []
        self.previous_deliver = lab.cal_clock.deliver
        lab.cal_clock.deliver = self.deliver

    def deliver(self, cpu, pc):
        self.previous_deliver(cpu, pc)
        now = self.lab.timer.cycles
        while True:
            # Stable explicit priority for simultaneous peripheral deadlines:
            # mask transition, USB, I2S. IRQ priorities are independently stock/fixture configured.
            deadlines = [(self.mask_events[self.mask_index][0], 0)] if self.mask_index < len(self.mask_events) else []
            if self.next_usb < len(self.arrivals): deadlines.append((self.arrivals[self.next_usb][0], 1))
            if self.word_index < self.limit_blocks * 48: deadlines.append((self.next_word, 2))
            if not deadlines or min(deadlines)[0] > now: return
            deadline, kind = min(deadlines)
            verify(0 <= now - deadline <= self.lab.cal_clock.budget,
                   'Timeline skipped a deadline instead of advancing at an instruction boundary')
            if kind == 0:
                enabled = self.mask_events[self.mask_index][1]
                if enabled: self.lab.irq.enabled |= 1 << USB_IRQ
                else: self.lab.irq.enabled &= ~(1 << USB_IRQ)
                self.masked = not enabled; self.mask_index += 1
            elif kind == 1:
                packet = self.arrivals[self.next_usb][1]
                if self.lab.usb.receive(packet): self.accepted.append(packet[6:])
                self.deadlines.append({'kind': 'usb', 'due': deadline - self.origin, 'actual': now - self.origin})
                self.next_usb += 1
            else:
                self.shift_word(deadline, now)
                self.word_index += 1; self.next_word += 2000

    def shift_word(self, deadline, now):
        if self.word_index % 48 == 0:
            flags, source_end, destination, link = struct.unpack('<4I', self.cpu.mem_read(self.address, 16))
            verify(flags in (0x2F1223, 0x2F1213) and destination == 0x40097E20 and
                   link % 16 == 0 and link != self.address and 0x20000000 <= link <= 0x20013D18,
                   'Unsupported original I2S reload descriptor')
            self.active = flags, source_end - 188, link
            self.buffer.clear()
        flags, source, link = self.active
        self.buffer.extend(self.cpu.mem_read(source + self.word_index % 48 * 4, 4))
        if self.word_index % 48 != 47: return
        pcm = bytes(self.buffer)
        if source == ZERO: verify(pcm == bytes(192), 'I2S silence descriptor emitted nonzero bytes')
        else:
            index = len(self.completed)
            verify(index < len(self.accepted) and pcm == self.accepted[index] and
                   source == USB_RING + index * 192 % 6144,
                   'Independent I2S timing emitted unreceived, reordered or corrupted PCM')
            self.completed.append(pcm)
        self.transfers.append({'due': deadline - self.origin, 'actual': now - self.origin,
                               'descriptor': hex(self.address), 'source': hex(source), 'silent': source == ZERO})
        self.address = link
        self.lab.dma.signal(a=(1 << 13) if not flags & 0x20 else 0,
                            b=(1 << 13) if flags & 0x20 else 0)

    def report(self):
        verify(self.word_index == self.limit_blocks * 48 and self.next_usb == len(self.packets) and
               self.mask_index == len(self.mask_events) and not self.masked,
               'Timeline did not reach its explicit end')
        verify(len(self.completed) == len(self.accepted) and
               all(t['silent'] for t in self.transfers[-8:]), 'Accepted audio did not drain to silence')
        verify(len({t['descriptor'] for t in self.transfers}) == 3, 'Original DMA ring did not reload all three descriptors')
        return {'supplied_stereo_word_rate_hz': 48000, 'supplied_bus_clock_hz': self.lab.timer.clock_hz,
                'supplied_schedule': self.schedule,
                'usb_events': self.deadlines, 'dma_blocks': self.transfers,
                'accepted_packets': len(self.accepted), 'not_accepted_packets': len(self.packets) - len(self.accepted),
                'pcm_bytes': len(self.completed) * 192,
                'source_accepted_sha256': hashlib.sha256(b''.join(self.accepted)).hexdigest(),
                'i2s_fifo_sha256': hashlib.sha256(b''.join(self.completed)).hexdigest(),
                'source_preserved': True, 'last_eight_blocks_silent': True,
                'whole_device_equivalence_proven': False, 'physical_bus_timing_proven': False}
