"""Compare a Dev2 candidate at the modeled boundaries of its stock wireless link."""
import hashlib

from replay_controller_i2s import i2s_checks
from replay_controller_spi import replay_spi
from replay_nxp_analog import replay_trigger_values
from replay_telink_duplex import replay_duplex
from replay_telink_startup import replay_startup, require
from usb_audio_trace import inspect


STOCK_RADIO_IMAGES = {
    'Dev1FW.bin': '09af87a6d3d4588ac2d49b7a5fad6630eeb790e8ead4677b6239486dd4f6693d',
    'Flash2FW.bin': 'b923c194baf57f78b9cda32f33097caeb5f89787658b3e7e1916f0bc63212e54',
}


def load_stock_radio(directory):
    images = {}
    for name, digest in STOCK_RADIO_IMAGES.items():
        image = (directory / name).read_bytes()
        require(hashlib.sha256(image).hexdigest() == digest, f'{name} differs from the pinned stock wireless image')
        images[name] = image
    return images


def check_dongle_capture(capture, address):
    report, blocks = inspect(capture, address)
    iso_out = {endpoint for endpoint in report['endpoints']
               if endpoint.endswith('/0') and int(endpoint.split('/')[0], 16) < 0x80}
    require(blocks and set(report['gip_audio_payload_sizes']) == {192}
            and iso_out == {'0x06/0'} and '0x87/0' in report['endpoints'],
            'Dongle capture lacks the stock Xbox audio endpoints or 192-byte GIP PCM')
    require(all(right[1] == left[1] % 255 + 1 for left, right in zip(blocks, blocks[1:])),
            'Dongle capture contains a GIP audio sequence gap')
    return report


def wireless_checks(stock, candidate, directory, capture, address):
    images = load_stock_radio(directory)
    radio = images['Flash2FW.bin']
    host_trace = check_dongle_capture(capture, address)
    dongle = replay_startup(images['Dev1FW.bin'], 'dongle',
                            inspect_application=lambda cpu: replay_duplex(cpu, radio))
    checks = {
        'nxp_telink_spi': lambda nxp: replay_startup(radio, 'radio', lambda cpu: replay_spi(cpu, nxp))['application'],
        'nxp_radio_i2s_boundary': lambda nxp: i2s_checks(radio, nxp),
        'nxp_analog_to_gip_report': replay_trigger_values,
    }
    boundaries = {}
    for name, check in checks.items():
        expected = check(stock)
        try:
            actual = expected if candidate == stock else check(candidate)
        except (RuntimeError, ValueError) as error:
            raise RuntimeError(f'{name}: {error}') from error
        require(actual == expected, f'{name} differs from the stock replay')
        boundaries[name] = actual

    with capture.open('rb') as source:
        capture_sha256 = hashlib.file_digest(source, 'sha256').hexdigest()
    return {
        'stock_radio_sha256': STOCK_RADIO_IMAGES,
        'dongle_usb_descriptors': dongle['xbox_usb'],
        'dongle_windows_capture_sha256': capture_sha256,
        'dongle_windows_capture': host_trace,
        'stock_radio_retry_and_reply_fixture': dongle['application'],
        'candidate_dev2_boundaries_matching_stock': boundaries,
        'physical_xbox_wireless_verified': False,
        'physical_xbox_checks': dict.fromkeys(
            ('cold_start', 'controller_reconnect', 'dongle_reconnect', 'buttons_and_analog_input',
             'headset_audio', 'game_rumble'), 'not_run'),
        'console_authentication_verified': False,
    }
