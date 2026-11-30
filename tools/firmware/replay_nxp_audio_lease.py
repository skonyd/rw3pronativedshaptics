"""Compiled independent MRT-channel lease under stalled foreground, offline only.

The interrupt must remain deliverable. Supplied clock cycles are not hardware
timing. Real channel allocation, physical motor stop and global-mask safety
remain unverified. This test never connects to or writes a controller.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from capstone import Cs, CS_ARCH_ARM, CS_MODE_THUMB, CS_MODE_MCLASS
from unicorn import UC_HOOK_MEM_WRITE
from unicorn.arm_const import UC_ARM_REG_PRIMASK, UC_ARM_REG_BASEPRI
from nxp_foreground_clock import ForegroundInstructionClock
from replay_nxp_dsp_stream import WindowLab
from nxp_dsp_stream import symbols
from nxp_usb_audio_out import word
from replay_nxp_clock import TimedLab
from replay_nxp_publication import STOCK_FRAME
from simulate_audio_haptics import (STOCK_SHA256, TAP_ENABLE, RETURN, USB_RING, MAIN_DISPATCH_CALL,
    tone, read_sensa_pwm, redirect_simulated_branch, verify)

LEASE, STATE, IRQ_ENTRY = 0x110000, 0x20024600, 0x110080
FIELDS = ('enabled', 'armed', 'observed_publications', 'renewals', 'stops', 'busy_deferrals', 'game_deferrals', 'failures')


def install_lease(lab, lease, *, enabled=True):
    verify(0 < len(lease) <= 4096 and lab.timer.clock_hz == 96000000 and not lab.timer.channels[1].interval and
           not lab.timer.channels[1].control and not lab.timer.channels[1].flag,
           'Lease requires a separate bounded module and unused MRT channel 1')
    lab.cpu.mem_map(LEASE, 4096); lab.cpu.mem_write(LEASE, lease)
    insn = list(Cs(CS_ARCH_ARM, CS_MODE_THUMB | CS_MODE_MCLASS).disasm(
        bytes(lab.cpu.mem_read(MAIN_DISPATCH_CALL, 4)), MAIN_DISPATCH_CALL))
    verify(len(insn) == 1 and insn[0].mnemonic == 'bl' and insn[0].op_str == '#0x100a00',
           'Foreground hook is not the expected versioned stream entry')
    redirect_simulated_branch(lab.cpu, MAIN_DISPATCH_CALL, LEASE,
                              bytes(lab.cpu.mem_read(MAIN_DISPATCH_CALL, 4)).hex(), link=True)
    vector = 0x8000 + (16 + 9) * 4
    verify(word(lab.cpu, vector) == 0x1485D, 'Unexpected original MRT vector')
    lab.cpu.mem_write(vector, struct.pack('<I', IRQ_ENTRY | 1))
    lab.cpu.mem_write(STATE, struct.pack('<8I', int(enabled), 0, 0, 0, 0, 0, 0, 0))
    lab.cpu.mem_write(TAP_ENABLE, struct.pack('<I', 1))


class LeaseLab(TimedLab):
    def __init__(self, image, stream, api, lease, *, enabled=True):
        super().__init__(image, stream, motors=True)
        self.api = api
        install_lease(self, lease, enabled=enabled)

    def state(self): return dict(zip(FIELDS, struct.unpack('<8I', self.cpu.mem_read(STATE, 32))))

    def feed(self, block=0):
        self.cpu.mem_write(USB_RING, tone(block, ((80, 190), (110, 230))))
        self.replay.call(self.api['audio_haptics_stream_enqueue'], RETURN, USB_RING, 192)

    def start(self):
        self.feed(); self.run()
        verify(self.values()[1] == self.values()[5] == 1 and self.values()[10] == 0,
               'Lease test lacks a real compiled nonzero publication')


def cases(image, stream, api, lease):
    results = {}
    for enabled in (False, True):
        lab = LeaseLab(image, stream, api, lease, enabled=enabled); lab.start()
        lab.advance_us(39999)
        verify(lab.values()[1] == 1 and lab.state()['stops'] == 0, 'Lease stopped before hardware deadline')
        before = read_sensa_pwm(lab.cpu, lab.registers)
        lab.advance_us(1)
        verify(lab.state()['stops'] == int(enabled) and lab.values()[1] == int(not enabled) and
               lab.values()[10] == int(enabled) and lab.state()['failures'] == 0,
               'Foreground-stall deadline did not match the selected lease policy')
        after = []
        for _ in range(16):
            lab.advance_us(1000); after.append(read_sensa_pwm(lab.cpu, lab.registers))
        verify(lab.cpu.mem_read(TAP_ENABLE, 4) == struct.pack('<I', 1), 'Supervisor changed the user input selector')
        results['enabled' if enabled else 'disabled_negative'] = {
            'lease':lab.state(), 'stock_clock':lab.clock(), 'deadline_supplied_us':40000,
            'pwm_before_deadline':before, 'pwm_after_stop':after,
            'foreground_calls_after_initial_publication':0, 'checked_irq_returns':lab.irq.checked_returns}
        if enabled:
            lab.feed(1); lab.run()
            verify(lab.values()[1] == 1 and lab.state()['renewals'] == 2,
                   'Fresh source/foreground did not restart after lease stop')
            lab.advance_us(40000)
            verify(lab.state()['stops'] == 2 and not lab.values()[1], 'Restart retained the expired lease deadline')
            results['fresh_restart_after_stop'] = lab.state()
    # A no-source run is insufficient: require an observable PWM difference
    # against the same occupied/stalled output without the supervisor.
    active, quiet = results['disabled_negative']['pwm_after_stop'], results['enabled']['pwm_after_stop']
    verify(any(a[:2] != q[:2] for a,q in zip(active, quiet)) and
           all(row[2:] == (0, 0) for row in active + quiet) and len(set(quiet[-8:])) == 1,
           f'Lease stop has no distinct palm PWM result or leaked to triggers: active={active}, quiet={quiet}')

    lab = LeaseLab(image, stream, api, lease); lab.start(); lab.advance_us(30000)
    lab.feed(1); lab.run()
    verify(lab.state()['renewals'] == 2, 'Fresh publication did not renew hardware lease')
    lab.advance_us(39999)
    verify(lab.values()[1] == 1 and lab.state()['stops'] == 0, 'Renewed lease kept the old deadline')
    lab.advance_us(1)
    verify(lab.state()['stops'] == 1 and not lab.values()[1], 'Renewed deadline failed to stop')
    results['fresh_publication_renewal'] = lab.state()

    for masking in ('primask', 'basepri', 'nvic'):
        lab = LeaseLab(image, stream, api, lease); lab.start()
        if masking == 'primask': lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 1)
        elif masking == 'basepri': lab.cpu.reg_write(UC_ARM_REG_BASEPRI, 0x40)
        else: lab.irq.enabled &= ~(1 << 9)
        lab.advance_us(120000)
        verify(lab.state()['armed'] == lab.values()[1] == 1 and lab.state()['stops'] == 0 and
               lab.timer.channels[1].flag, 'Masked lease falsely reported a completed stop')
        clock_before = lab.clock()
        if masking == 'primask': lab.cpu.reg_write(UC_ARM_REG_PRIMASK, 0)
        elif masking == 'basepri': lab.cpu.reg_write(UC_ARM_REG_BASEPRI, 0)
        else: lab.irq.enabled |= 1 << 9
        lab.irq.service(instruction_limit=150000)
        verify(lab.state()['stops'] == 1 and lab.values()[1] == 0 and lab.clock() < 250,
               'Pending elapsed deadline incorrectly depended on 250 software ticks')
        results['masked_'+masking] = {'lease':lab.state(), 'stock_clock_before_release':clock_before,
            'stop_only_after_interrupt_release':True, 'supplied_mask_us':120000}

    lab = LeaseLab(image, stream, api, lease); lab.start(); lab.advance_us(39999)
    # Explicit occupied-decoder fault: its consumer IRQ is unavailable while
    # the separate MRT deadline remains deliverable. A bare flag seed with
    # normal motor IRQs is not persistent: stock code clears it itself.
    lab.irq.enabled &= ~((1 << 13) | (1 << 36))
    lab.cpu.mem_write(0x20000EC4, b'\1'); lab.advance_us(5001)
    verify(lab.state()['busy_deferrals'] >= 5 and lab.state()['stops'] == 0 and lab.values()[1] == 1,
           f'Occupied decoder falsely stopped or recursed: {lab.state()}, owns={lab.values()[1]}')
    deferred = lab.state()['busy_deferrals']
    lab.irq.enabled |= (1 << 13) | (1 << 36)
    lab.irq.service(instruction_limit=150000)
    lab.advance_us(1000)
    verify(lab.state()['stops'] == 1 and not lab.values()[1], 'Deferred lease failed to retry after decoder release')
    results['busy_decoder_deferred_then_retried'] = {'deferrals_before_release':deferred, 'lease':lab.state()}

    lab = LeaseLab(image, stream, api, lease); lab.start(); lab.advance_us(11000)
    before = bytes(lab.cpu.mem_read(STOCK_FRAME, 64)); lab.packet(); lab.send()
    # Existing independent copy observer builds this from the actual source
    # pointer/count before the original memcpy, plus the retained old tail.
    # Zero-padding the short command would falsely reject stock behavior.
    frame = lab.game_copy_before
    verify(frame is not None and frame != before and lab.values()[2] == 1 and lab.cpu.mem_read(STOCK_FRAME, 64) == frame,
           f'Game-priority control did not take ownership: state={lab.values()}, actual={bytes(lab.cpu.mem_read(STOCK_FRAME,64)).hex()}, expected={frame.hex()}')
    lab.advance_us(40000)
    verify(lab.state()['game_deferrals'] == 1 and lab.state()['stops'] == 0 and
           lab.cpu.mem_read(STOCK_FRAME, 64) == frame and lab.cpu.mem_read(0x20000B2C, 1) == b'\1',
           'Lease erased or decoded a pending real-handler game frame')
    lab.run()
    verify(lab.observed_decodes[-1] == frame and lab.values()[1] == 0,
           'Original foreground did not retain game command after lease deferral')
    results['original_game_packet_priority'] = lab.state()
    return results


def instruction_timed_stall(image, stream, api, lease):
    lab = WindowLab(image, stream, candidate=True, budget=7)
    lab.drain(); lab.wait_clock = lab.release_wait_clock = False
    install_lease(lab, lease)
    lab.cpu.mem_write(TAP_ENABLE, struct.pack('<I', 1))
    lab.cpu.mem_write(USB_RING, tone(0, ((80, 190), (110, 230))))
    # Supplied fault program: a bounded real ARM loop instead of the main
    # foreground. No host clock writes or host-built output frames.
    lab.cpu.mem_write(0x7000, bytes.fromhex('0138fdd17047'))
    armed, stopped = [], []
    def event(cpu, access, address, size, value, data):
        verify(size == 4, 'Unexpected lease event width')
        if address == 0x4000D010 and value == 0x803A9800:
            armed.append(lab.timer.cycles)
        if address == STATE + 16 and value:
            stopped.append(lab.timer.cycles)
    lab.cpu.hook_add(UC_HOOK_MEM_WRITE, event, begin=0x4000D010, end=0x4000D013)
    lab.cpu.hook_add(UC_HOOK_MEM_WRITE, event, begin=STATE + 16, end=STATE + 19)
    clock = ForegroundInstructionClock(lab); clock.enabled = True
    lab.replay.call(api['audio_haptics_stream_enqueue'], RETURN, USB_RING, 192)
    lab.replay.call(MAIN_DISPATCH_CALL, MAIN_DISPATCH_CALL + 4, instruction_limit=150000)
    verify(word(lab.cpu, STATE + 4) == lab.values()[1] == 1 and len(armed) == 1,
           'Instruction-timed lease was not armed by a compiled publication')
    calls = 0
    for _ in range(32):
        lab.replay.call(0x7000, RETURN, 20000, instruction_limit=500000)
        calls += 1
        if lab.timer.cycles >= armed[0] + 3840000 + 8 * 96000: break
    else: raise RuntimeError('Bounded stall loops did not cover the lease deadline')
    clock.enabled = False
    timing = clock.report()
    verify(len(stopped) == 1 and stopped[0] >= armed[0] + 3840000 and
           lab.values()[1] == 0 and lab.values()[10] == 1 and lab.clock() < 250 and
           not lab.irq.frames and not lab.irq.active,
           'Charged foreground stall did not independently expire and unwind')
    return {'clock':timing, 'lease_arm_bus_cycle':armed[0], 'stop_bus_cycle':stopped[0],
            'deadline_bus_cycles':3840000, 'stop_service_overdue_bus_cycles':stopped[0]-armed[0]-3840000,
            'stock_counter_at_end':lab.clock(), 'checked_irq_returns':lab.irq.checked_returns,
            'fault_loop_calls':calls, 'fault_loop_iterations':calls * 20000,
            'physical_stop_or_wcet_proven':False}


def guards(image, stream, lease):
    rejected = []
    for name in ('empty_module', 'oversized_module', 'wrong_clock', 'occupied_channel'):
        lab = TimedLab(image, stream, motors=True)
        binary = lease
        if name == 'empty_module': binary = b''
        elif name == 'oversized_module': binary = bytes(4097)
        elif name == 'wrong_clock': lab.timer.clock_hz = 48000000
        else: lab.timer.channels[1].interval = 100
        before = bytes(lab.cpu.mem_read(MAIN_DISPATCH_CALL, 4))
        try: install_lease(lab, binary)
        except RuntimeError:
            verify(lab.cpu.mem_read(MAIN_DISPATCH_CALL, 4) == before,
                   'Rejected lease changed foreground before guard')
            rejected.append(name)
        else: raise RuntimeError('Invalid lease configuration accepted: '+name)
    return rejected


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ('stock','stream','elf','lease'):p.add_argument(name,type=Path)
    a=p.parse_args(); image,stream,elf,lease=(getattr(a,n).read_bytes() for n in ('stock','stream','elf','lease'))
    verify(hashlib.sha256(image).hexdigest()==STOCK_SHA256, 'Unexpected stock firmware')
    api=symbols(elf,stream)
    report={'cases':cases(image,stream,api,lease),
        'instruction_timed_stall':instruction_timed_stall(image,stream,api,lease),
        'invalid_installations_rejected':guards(image,stream,lease),
        'foreground_stall_stop_with_deliverable_irq_proven':True,
        'independent_stop_under_masked_interrupts_proven':False,
        'physical_motor_stop_proven':False,'whole_device_equivalence_proven':False,'flashable_candidate_ready':False,
        'input_sha256':{n:hashlib.sha256(b).hexdigest() for n,b in
                        (('stock',image),('stream',stream),('elf',elf),('lease',lease))}}
    print(json.dumps(report,indent=2))


if __name__=='__main__':main()
