"""Run the current offline Wolverine firmware replays with one input set."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys

from usb_audio_trace import inspect


def run_stage(name, script, arguments, output, timeout=1800):
    print(f"Running {name}", file=sys.stderr, flush=True)
    optimization = ["-" + "O" * sys.flags.optimize] if sys.flags.optimize else []
    command = [sys.executable, *optimization, "-B", str(Path(__file__).with_name(script)), *map(str, arguments)]
    try:
        result = subprocess.run(command, capture_output=True, encoding="utf-8", errors="replace",
                                check=False, timeout=timeout)
    except subprocess.TimeoutExpired as error:
        log = output / f"{name}.log"
        details = "\n".join(part.decode("utf-8", errors="replace") if isinstance(part, bytes) else part
                            for part in (error.stderr, error.stdout) if part)
        log.write_text(f"Stage exceeded {timeout} seconds\n" + details, encoding="utf-8")
        return {"passed": False, "timed_out": True, "log": log.name}
    try:
        report = json.loads(result.stdout) if result.returncode == 0 else None
    except json.JSONDecodeError:
        report = None
    if not report or not isinstance(report, (dict, list)):
        log = output / f"{name}.log"
        log.write_text(result.stderr + result.stdout, encoding="utf-8")
        return {"passed": False, "returncode": result.returncode, "log": log.name}
    path = output / f"{name}.json"
    path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return {"passed": True, "report": path.name}


def write_pcm_trace(capture, usb_address, path):
    report, blocks = inspect(capture, usb_address)
    if not 0 < len(blocks) <= 15000 or set(report["gip_audio_payload_sizes"]) != {192}:
        raise ValueError(f"Expected contiguous 192-byte GIP audio in {capture} at USB address {usb_address}")
    if any(current[1] != previous[1] % 255 + 1 for previous, current in zip(blocks, blocks[1:])):
        raise ValueError(f"GIP audio sequence gap in {capture} at USB address {usb_address}")
    path.write_text(json.dumps([{"urb_timestamp_us": timestamp, "sequence": sequence, "payload_hex": data.hex()}
                               for timestamp, sequence, data in blocks]), encoding="utf-8")
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("images", type=Path, help="Directory containing locally extracted Dev2FW, Dev1FW and Flash2FW .bin files")
    parser.add_argument("dsp", type=Path, help="Compiled Cortex-M4 simulator module from build_audio_replay.ps1")
    parser.add_argument("wired_capture", type=Path, help="Wired USBPcap capture with verified stereo PCM16 at 48 kHz")
    parser.add_argument("dongle_capture", type=Path, help="HyperSpeed USBPcap capture in the same format")
    parser.add_argument("--wired-usb-address", type=int, default=1)
    parser.add_argument("--dongle-usb-address", type=int, default=9)
    parser.add_argument("--active-stereo-excerpt", type=int, metavar="START",
                        help="Replay 128 active stereo slots at this index of both captures into the NXP PWM model")
    parser.add_argument("--output", type=Path, default=Path("TestResults/firmware-lab/suite"))
    parser.add_argument("--stream-dsp", type=Path, help="Optional versioned DMA-fed DSP binary; legacy DSP remains separate")
    parser.add_argument("--stream-elf", type=Path, help="Matching unstripped ELF for --stream-dsp")
    parser.add_argument("--lease-dsp", type=Path, help="Optional foreground-stall supervisor; requires both stream inputs")
    parser.add_argument("--usb-class-guard", type=Path,
                        help="Replay the wired USB class lifecycle with stock and guarded callbacks")
    parser.add_argument("--pc-usb-capture", type=Path, help="Optional USBPcap trace of PC-mode enumeration")
    parser.add_argument("--pc-usb-address", type=int, default=17)
    parser.add_argument("--require-wired-recovery", action="store_true",
                        help="Fail the suite if captured startup cannot deliver fresh EP3 PCM across reset")
    parser.add_argument("--stage-timeout", type=int, default=1800, metavar="SECONDS",
                        help="Wall-clock limit for one replay stage (default: 1800)")
    parser.add_argument("--only-stage", action="append", default=[], metavar="NAME",
                        help="Select a named stage. Repeat to run several stages.")
    args = parser.parse_args()
    if not all(1 <= address <= 127 for address in
               (args.wired_usb_address, args.dongle_usb_address, args.pc_usb_address)):
        parser.error("USB addresses must be in 1–127")
    if args.active_stereo_excerpt is not None and args.active_stereo_excerpt < 0:
        parser.error("active stereo excerpt start must be nonnegative")
    if bool(args.stream_dsp) != bool(args.stream_elf):
        parser.error("--stream-dsp and --stream-elf must be supplied together")
    if args.lease_dsp and not args.stream_dsp:
        parser.error("--lease-dsp requires --stream-dsp and --stream-elf")
    if not 1 <= args.stage_timeout <= 3600:
        parser.error("stage timeout must be in 1–3600 seconds")

    nxp, dongle, radio = (args.images / f"{stem}.bin" for stem in ("Dev2FW", "Dev1FW", "Flash2FW"))
    inputs = {"nxp_image": nxp, "dongle_image": dongle, "controller_radio_image": radio, "dsp": args.dsp,
              "wired_capture": args.wired_capture, "dongle_capture": args.dongle_capture}
    if args.stream_dsp:
        inputs.update(stream_dsp=args.stream_dsp, stream_elf=args.stream_elf)
    if args.lease_dsp:
        inputs['lease_dsp'] = args.lease_dsp
    if args.usb_class_guard:
        inputs['usb_class_guard'] = args.usb_class_guard
    if args.pc_usb_capture:
        inputs['pc_usb_capture'] = args.pc_usb_capture
    for path in inputs.values():
        if not path.is_file() or path.stat().st_size == 0:
            parser.error(f"Missing or empty replay input: {path}")
    if args.stream_dsp and hashlib.sha256(args.dsp.read_bytes()).digest() == hashlib.sha256(args.stream_dsp.read_bytes()).digest():
        parser.error("The positional legacy DSP and --stream-dsp must be separate module versions")

    output = args.output
    summary_path = output / "summary.json"
    wired_pcm = output / "wired-pcm.json"
    dongle_pcm = output / "dongle-pcm.json"
    config = ("--usb-address", args.dongle_usb_address)
    capture = ("--dongle-usb-trace", args.dongle_capture, *config)
    excerpt = () if args.active_stereo_excerpt is None else ("--active-stereo-excerpt", args.active_stereo_excerpt)
    publication_captures = () if args.active_stereo_excerpt is None else (
        "--wired-pcm-trace", wired_pcm, "--dongle-pcm-trace", dongle_pcm,
        "--captured-excerpt-start", args.active_stereo_excerpt)
    stages = (
        ("telink-startup", "replay_telink_startup.py", (dongle, radio, *capture)),
        ("dongle-usb", "replay_telink_usb.py", (dongle, args.dongle_capture, *config)),
        ("telink-radio-audio", "replay_telink_radio.py", (radio,)),
        ("telink-dongle-to-radio", "replay_telink_link.py", (dongle, radio, *capture)),
        ("telink-duplex-retry", "replay_telink_duplex.py", (dongle, radio)),
        ("voice-usb-capture", "usb_voice_trace.py", (args.dongle_capture, args.dongle_usb_address)),
        ("telink-voice-uplink", "replay_telink_uplink.py", (radio, dongle, *capture)),
        ("controller-spi", "replay_controller_spi.py", (radio, nxp)),
        ("controller-i2s", "replay_controller_i2s.py", (radio, nxp)),
        ("nxp-analog", "replay_nxp_analog.py", (nxp,)),
        ("nxp-startup-i2c", "replay_nxp_startup.py", (nxp, args.dsp)),
        ("nxp-exceptions", "replay_nxp_exceptions.py", (nxp, args.dsp)),
        ("nxp-fpu-exceptions", "replay_nxp_fpu.py", (nxp, args.dsp)),
        ("nxp-dma-preemption", "replay_nxp_dma_preemption.py", (nxp, args.dsp)),
        ("nxp-publication", "replay_nxp_publication.py", (nxp, args.dsp, *publication_captures)),
        ("nxp-clock", "replay_nxp_clock.py", (nxp, args.dsp, *publication_captures)),
        ("nxp-watchdog", "replay_nxp_watchdog.py", (nxp, args.dsp)),
        ("nxp-foreground-loop", "replay_nxp_loop.py", (nxp, args.dsp, *publication_captures)),
        ("nxp-foreground-i2c", "replay_nxp_loop_i2c.py", (nxp, args.dsp)),
        ("nxp-rgb-spi", "replay_nxp_rgb_spi.py", (nxp, args.dsp)),
        ("nxp-gpio-delay", "replay_nxp_power_gpio.py", (nxp, args.dsp)),
        ("nxp-release-i2c", "replay_nxp_release_i2c.py", (nxp, args.dsp)),
        ("nxp-foreground-adc", "replay_nxp_foreground_adc.py", (nxp, args.dsp)),
        ("nxp-adc-recovery", "replay_nxp_adc_recovery.py", (nxp, args.dsp)),
        ("nxp-adc-dual-sequence", "replay_nxp_adc_dual.py", (nxp, args.dsp)),
        ("nxp-calibration-time", "replay_nxp_calibration_time.py", (nxp, args.dsp)),
        ("nxp-usb-arrivals", "replay_nxp_usb_arrivals.py", (nxp, args.dsp, args.wired_capture)),
        ("nxp-usb-audio-out", "replay_nxp_usb_out.py",
         (nxp, args.dsp, args.wired_capture, "--address", args.wired_usb_address)),
        ("nxp-usb-recovery", "replay_nxp_usb_recovery.py", (nxp, args.dsp)),
        ("nxp-usb-i2s-time", "replay_nxp_usb_i2s_time.py", (nxp, args.dsp)),
        ("nxp-foreground-time", "replay_nxp_foreground_time.py", (nxp, args.dsp)),
        ("nxp-dsp-ingestion", "replay_nxp_dsp_ingestion.py",
         (nxp, args.dsp, Path(__file__).resolve().parents[2] / "docs/firmware/validation/20261129-foreground-time.json")),
        ("nxp-usb-skip", "replay_nxp_usb_skip.py", (nxp, args.dsp)),
        ("nxp-usb-bus-reset", "replay_nxp_usb_bus_reset.py", (nxp, args.dsp)),
        ("nxp-wired-dsp", "simulate_audio_haptics.py", (nxp, args.dsp, "--verified-pcm-trace", wired_pcm, *excerpt)),
        ("nxp-dongle-dsp", "simulate_audio_haptics.py", (nxp, args.dsp, "--verified-pcm-trace", dongle_pcm, *excerpt)),
    )
    if args.stream_dsp:
        stages += (("nxp-dsp-stream", "replay_nxp_dsp_stream.py", (nxp, args.stream_dsp, args.stream_elf)),
                   ("nxp-stream-faults", "replay_nxp_stream_faults.py", (nxp, args.stream_dsp, args.stream_elf)))
    if args.lease_dsp:
        stages += (("nxp-audio-lease", "replay_nxp_audio_lease.py",
                    (nxp, args.stream_dsp, args.stream_elf, args.lease_dsp)),
                   ("nxp-usb-lease-reset", "replay_nxp_usb_lease_reset.py",
                    (nxp, args.stream_dsp, args.stream_elf, args.lease_dsp)))
    if args.usb_class_guard or args.require_wired_recovery:
        guard = ("--guard", args.usb_class_guard) if args.usb_class_guard else ()
        stages += (("nxp-usb-class", "replay_nxp_usb_class.py",
                    (nxp, args.dsp, args.wired_capture, "--address", args.wired_usb_address, *guard)),)
    if args.pc_usb_capture:
        stages += (("nxp-pc-usb-class", "replay_nxp_usb_class.py",
                    (nxp, args.dsp, args.pc_usb_capture, "--address", args.pc_usb_address, "--pc")),)
    selected = set(args.only_stage)
    if selected:
        unknown = selected - {name for name, _, _ in stages}
        if unknown:
            parser.error(f"Unknown or unconfigured stage: {', '.join(sorted(unknown))}")
        if args.require_wired_recovery and "nxp-usb-class" not in selected:
            parser.error("--require-wired-recovery requires the nxp-usb-class stage")
        stages = tuple(stage for stage in stages if stage[0] in selected)
    output.mkdir(parents=True, exist_ok=True)
    summary = {"scope": "offline stock and candidate replay with modeled peripherals",
               "passed": False, "complete": False, "active_stereo_excerpt": args.active_stereo_excerpt,
               "focused_run": bool(selected),
               "coverage": {"wired_audio_after_usb_reset": "not_run",
                            "configured_usb_reset_with_dsp_and_lease": "not_run",
                            "pc_usb_descriptor_comparison": "not_run",
                            "resident_bootloader_and_recovery": "not_modeled",
                            "console_authentication_and_physical_usb": "not_verified",
                            "physical_rf_i2s_and_motor_output": "not_verified",
                            "installed_candidate_and_physical_timing": "not_verified"},
               "required_wired_recovery": args.require_wired_recovery,
               "input_sha256": {name: hashlib.sha256(path.read_bytes()).hexdigest() for name, path in inputs.items()},
               "stages": {name: {"passed": None} for name, _, _ in stages}}

    def save_summary():
        temporary = summary_path.with_suffix(".tmp")
        temporary.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
        temporary.replace(summary_path)

    save_summary()
    try:
        summary["captures"] = {"wired": write_pcm_trace(args.wired_capture, args.wired_usb_address, wired_pcm),
                               "dongle": write_pcm_trace(args.dongle_capture, args.dongle_usb_address, dongle_pcm)}
    except ValueError as error:
        summary["input_error"] = str(error)
        save_summary()
        parser.error(str(error))
    save_summary()
    for name, script, arguments in stages:
        stage = run_stage(name, script, arguments, output, args.stage_timeout)
        summary["stages"][name] = stage
        if name == "nxp-usb-class":
            if stage["passed"]:
                report = json.loads((output / stage["report"]).read_text(encoding="utf-8"))
                summary["coverage"]["wired_audio_after_usb_reset"] = (
                    "verified" if report["fresh_ep3_pcm_before_and_after_reset"] else "blocked_at_ep3")
            else:
                summary["coverage"]["wired_audio_after_usb_reset"] = "stage_failed"
        elif name == "nxp-usb-lease-reset":
            summary["coverage"]["configured_usb_reset_with_dsp_and_lease"] = (
                "verified" if stage["passed"] else "stage_failed")
        elif name == "nxp-pc-usb-class":
            if stage["passed"]:
                report = json.loads((output / stage["report"]).read_text(encoding="utf-8"))
                summary["coverage"]["pc_usb_descriptor_comparison"] = (
                    "exact" if report["matched_pc_descriptors_before_and_after_reset"] else "endpoint_fields_differ")
            else:
                summary["coverage"]["pc_usb_descriptor_comparison"] = "stage_failed"
        save_summary()
    summary["passed"] = all(stage["passed"] for stage in summary["stages"].values())
    if args.require_wired_recovery and summary["coverage"]["wired_audio_after_usb_reset"] != "verified":
        summary["passed"] = False
    summary["complete"] = True
    save_summary()
    print(summary_path)
    return 0 if summary["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
