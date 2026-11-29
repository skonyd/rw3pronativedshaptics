"""Supplied instruction budget outside the two previously timed busy waits.

This closes the exercised foreground/ISR instruction accounting, not silicon
cycle timing, exception-entry cost, serial bus timing or a whole-system boot.
"""
import struct

from unicorn import UC_HOOK_CODE, UC_HOOK_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_IPSR
from replay_nxp_power_gpio import CORE_CLOCK
from simulate_audio_haptics import verify


class ForegroundInstructionClock:
    def __init__(self, lab):
        self.lab, self.enabled = lab, False
        self.budget = lab.cal_clock.budget
        verify(self.budget == lab.delay_clock.budget and not lab.wait_clock and not lab.release_wait_clock,
               'Global instruction timing forbids older supplied I2C wait quanta')
        self.core_hz = lab.delay_clock.core_hz
        self.foreground_instructions = self.handler_instructions = 0
        self.bus_cycles = self.wdclk_cycles = 0
        self.start_bus, self.start_wdt = lab.timer.cycles, lab.wdt.cycles
        self.start_bus_fraction = lab.delay_clock.bus_remainder
        self.start_wdt_fraction = lab.delay_clock.wdt_remainder
        self.delay_start, self.calibration_start = len(lab.delay_clock.records), len(lab.cal_clock.records)
        lab.cpu.hook_add(UC_HOOK_CODE, self.step)
        lab.cpu.hook_add(UC_HOOK_MEM_WRITE, self.clock_change, begin=CORE_CLOCK, end=CORE_CLOCK + 3)

    def clock_change(self, cpu, access, address, size, value, data):
        verify(not self.enabled, 'Core-clock transition outside supplied foreground timing')

    def step(self, cpu, pc, size, data):
        lab, irq = self.lab, self.lab.irq
        if not self.enabled or lab.cal_clock.active is not None or lab.delay_clock.active is not None: return
        if irq.context_restart or (irq.servicing and irq.preempt is not None) or (
                not irq.servicing and irq.foreground_irq): return
        if cpu.reg_read(UC_ARM_REG_IPSR): self.handler_instructions += 1
        else: self.foreground_instructions += 1
        clock = lab.delay_clock
        clock.bus_remainder += self.budget * lab.timer.clock_hz
        cycles, clock.bus_remainder = divmod(clock.bus_remainder, self.core_hz)
        clock.wdt_remainder += self.budget * lab.wdt.clock_hz
        wdclk, clock.wdt_remainder = divmod(clock.wdt_remainder, self.core_hz)
        lab.timer.advance(cycles)
        for motor in lab.motors: motor.advance(cycles)
        lab.wdt.advance(wdclk)
        self.bus_cycles += cycles; self.wdclk_cycles += wdclk
        lab.cal_clock.deliver(cpu, pc)

    def report(self):
        lab = self.lab
        records = lab.delay_clock.records[self.delay_start:] + lab.cal_clock.records[self.calibration_start:]
        extra_bus = sum(r['bus_cycles'] for r in records)
        extra_wdt = sum(r['wdclk_cycles'] for r in records)
        instructions = self.foreground_instructions + self.handler_instructions
        instructions += sum(r['foreground_instructions'] + r['handler_instructions'] for r in records)
        bus, wdt = lab.timer.cycles - self.start_bus, lab.wdt.cycles - self.start_wdt
        verify(bus == self.bus_cycles + extra_bus and wdt == self.wdclk_cycles + extra_wdt and
               not lab.wait_events and not lab.release_wait_events and
               struct.unpack('<I', lab.cpu.mem_read(CORE_CLOCK, 4))[0] == self.core_hz,
               'Unaccounted/double-charged time or old wait-quantum injection')
        for elapsed, frequency, before, after in (
                (bus, lab.timer.clock_hz, self.start_bus_fraction, lab.delay_clock.bus_remainder),
                (wdt, lab.wdt.clock_hz, self.start_wdt_fraction, lab.delay_clock.wdt_remainder)):
            verify(elapsed * self.core_hz + after - before == instructions * self.budget * frequency,
                   'Global/wait clock fractional conservation failed')
        return {'foreground_instructions_outside_waits': self.foreground_instructions,
                'handler_instructions_outside_waits': self.handler_instructions,
                'total_observed_instructions': instructions, 'supplied_cycles_per_instruction': self.budget,
                'bus_cycles': bus, 'wdclk_cycles': wdt, 'timed_wait_records': len(records),
                'older_i2c_wait_quanta_disabled': True, 'fractional_conservation_checked': True,
                'physical_cycles_or_full_boot_proven': False}
