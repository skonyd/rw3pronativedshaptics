"""Stock-preserving regression checks on the exact Dev2 application bytes."""
import hashlib
import struct

from unicorn import UC_PROT_EXEC, UC_PROT_READ, UcError
from unicorn.arm_const import UC_ARM_REG_PC, UC_ARM_REG_SP

from audit_dev2_hex import STOCK_START
from replay_nxp_rgb_spi import codec_cases
from replay_nxp_watchdog import WatchdogLab, expect_reset, loop_header_cases
from simulate_audio_haptics import (
    Replay, STOCK_MAIN, check_deferred_profile_write, check_dma_arrival_variation,
    check_eeprom_calibration, check_eeprom_user_profile, check_sensa_pwm,
    check_sensa_trigger_pwm, check_stock_profile_calibration, model_syscon_reset,
    read_sensa_pwm, verify,
)

RAM_START = 0x20000000
RAM_BYTES = 0x28000
INITIALIZED_BYTES = 0xA00
BSS_BYTES = 0x13328


def reset_scatter(image):
    stack, entry = struct.unpack_from('<II', image)
    cpu = Replay(image).cpu
    cpu.mem_map(0xE000E000, 4096)
    model_syscon_reset(cpu)
    cpu.mem_protect(STOCK_START, 0x30000, UC_PROT_READ | UC_PROT_EXEC)
    initialized_hashes = []
    # Run the real vector twice without substituting a stock branch or module.
    for dirty in (b'\xA5', b'\x5A'):
        cpu.mem_write(RAM_START, dirty * RAM_BYTES)
        for address in (0xE000ED08, 0xE000ED88):
            cpu.mem_write(address, bytes(4))
        cpu.reg_write(UC_ARM_REG_SP, stack)
        cpu.emu_start(entry, STOCK_MAIN, count=200000)
        verify(cpu.reg_read(UC_ARM_REG_PC) == STOCK_MAIN, 'Stock main entry was not reached')
        verify(cpu.reg_read(UC_ARM_REG_SP) == stack, 'Reset changed the initial stack')
        verify(read_sensa_pwm(cpu, (0xE000ED08, 0xE000ED88)) == (STOCK_START, 0xF00000),
               'Reset did not initialize VTOR and CPACR')
        verify(cpu.mem_read(RAM_START + INITIALIZED_BYTES, BSS_BYTES) == bytes(BSS_BYTES),
               'Reset left dirty stock BSS')
        initialized = cpu.mem_read(RAM_START, INITIALIZED_BYTES)
        initialized_hashes.append(hashlib.sha256(initialized).hexdigest())
    return {'runs': len(initialized_hashes), 'initialized_ram_sha256': initialized_hashes,
            'initialized_bytes': INITIALIZED_BYTES, 'zeroed_bss_bytes': BSS_BYTES}


def factory_eeprom(stock, image):
    regions = {'user_profile': (0x34F66, 0x544), 'calibration': (0x354CE, 0xDD)}
    hashes = {}
    for name, (address, size) in regions.items():
        start = address - STOCK_START
        factory = image[start:start + size]
        verify(factory == stock[start:start + size], f'Stock fallback {name} changed at {address:#x}')
        hashes[name] = hashlib.sha256(factory).hexdigest()
    return hashes


def watchdog(image, dsp):
    report = loop_header_cases(image, dsp)
    lab = WatchdogLab(image, dsp)
    lab.wdt.advance(lab.wdt.timeout * 4)
    verify(lab.wdt.tv == 0 and lab.wdt.reset_reason is None, 'Wrong terminal watchdog boundary')
    expect_reset(lambda: lab.wdt.advance(4), lab.wdt, 'counter_expired')
    return {**report, 'stalled_loop_reset_request': lab.wdt.reset_reason}


def rgb_spi(image, dsp):
    return codec_cases(image, dsp, candidate=False)


def stock_regressions(stock, image):
    report = {}
    try:
        reference = reset_scatter(stock)
        candidate = reference if stock == image else reset_scatter(image)
        verify(candidate == reference, 'Reset initialized data differs from pinned stock')
        report['reset_ram'] = {'status': 'passed', **candidate}
    except (RuntimeError, UcError) as error:
        report['reset_ram'] = {'status': 'failed', 'message': str(error)}
    try:
        report['factory_eeprom'] = {'status': 'passed', **factory_eeprom(stock, image)}
    except RuntimeError as error:
        report['factory_eeprom'] = {'status': 'failed', 'message': str(error)}
    for check in (check_eeprom_calibration, check_eeprom_user_profile, check_deferred_profile_write,
                  check_stock_profile_calibration, check_sensa_pwm, check_sensa_trigger_pwm,
                  check_dma_arrival_variation, rgb_spi, watchdog):
        name = check.__name__.removeprefix('check_')
        try:
            reference = check(stock, None)
            candidate = reference if stock == image else check(image, None)
            verify(candidate == reference, 'Behavior differs from pinned stock in this fixture')
            report[name] = {'status': 'passed', 'result': candidate}
        except (RuntimeError, UcError, ValueError) as error:
            report[name] = {'status': 'failed', 'message': str(error)}
    return report
