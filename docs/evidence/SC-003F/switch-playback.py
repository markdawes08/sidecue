"""Run the opt-in, two-output SC-003F fixture from the repository root."""

import argparse
from datetime import datetime
import json
from pathlib import Path
import subprocess
import time


def check_raw_lifetimes(name, source, final_epoch):
    events = source.get("RawLifetime")
    if not isinstance(events, list) or not events:
        raise ValueError(f"{name} has no raw lifetime evidence. Use the probe that records native stop and disposal.")

    by_epoch = {}
    for event in events:
        if not isinstance(event, dict) or type(event.get("Epoch")) is not int or event["Epoch"] < 0:
            raise ValueError(f"{name} has an invalid raw lifetime record.")
        by_epoch.setdefault(event["Epoch"], []).append(event)

    for epoch in source["Epochs"]:
        if (epoch["Frames"] or epoch.get("RawConsumedFormats")) and epoch["EpochNumber"] not in by_epoch:
            raise ValueError(f"{name} epoch {epoch['EpochNumber']} has frames without a raw lifetime.")

    for number, records in by_epoch.items():
        stream = f"{name} raw epoch {number}"
        if number > final_epoch or (name == "Microphone" and number != final_epoch):
            raise ValueError(f"{stream} was unexpected for this switch.")
        if [event.get("Stage") for event in records] != ["Opened", "StopRequested", "StopCompleted", "Disposed"]:
            raise ValueError(f"{stream} lacks an ordered open, stop request, stop completion and disposal.")
        _, requested, completed, disposed = records
        reasons = ("End",) if number == final_epoch else ("Recovery", "Pause")
        reason = requested.get("Reason")
        if reason not in reasons or completed.get("Reason") != reason:
            raise ValueError(f"{stream} did not complete the expected stop ({' or '.join(reasons)}).")

        # A switched-away playback endpoint can already be unavailable when released.
        allowed = [("Stopped", None)]
        if number != final_epoch:
            allowed.append(("Failed", "DeviceUnavailable"))
        for event in (completed, disposed):
            terminal = (event.get("RawTerminalState"), event.get("RawTerminalError", "Missing"))
            if terminal not in allowed:
                raise ValueError(f"{stream} recorded {terminal} at {event['Stage']}.")


def check_report(report):
    for name, label in (("Microphone", "Microphone"), ("Loopback", "RemotePlayback")):
        source = report[name]
        if (source["Source"] != label or not source["ValidIdentity"] or not source["ValidTimeline"]
                or source["OmittedEpochEvents"] or source["TerminalState"] != "Stopped" or source["TerminalError"]):
            raise ValueError(f"{name} failed source checks (terminal {source['TerminalState']}, {source['TerminalError']}).")
        epochs = [epoch for epoch in source["Epochs"] if epoch["Frames"]]
        # A bounded reopen attempt can end before the first frame arrives.
        if name == "Microphone" and [epoch["EpochNumber"] for epoch in source["Epochs"]] != [0]:
            raise ValueError(f"{name} did not record the expected epochs.")
        if len(epochs) != (1 if name == "Microphone" else 3):
            raise ValueError(f"{name} did not record the expected epochs.")
        for epoch in epochs:
            if not epoch["ValidFormat"] or not epoch["OrderedSequences"] or epoch["Failures"]:
                raise ValueError(f"{name} had missing, invalid or failed output.")
        for outgoing, incoming in zip(epochs, epochs[1:]):
            if (outgoing["Gaps"].get("DeviceUnavailable:Unknown", {}).get("Count", 0) < 1
                    or incoming["EarliestStartMicroseconds"] < outgoing["LatestEndMicroseconds"]):
                raise ValueError(f"{name} did not record the expected gap between epochs.")
        check_raw_lifetimes(name, source, epochs[-1]["EpochNumber"])
    mic = report["Microphone"]["Epochs"][0]
    playback = [epoch for epoch in report["Loopback"]["Epochs"] if epoch["Frames"]]
    if (mic["EarliestStartMicroseconds"] >= playback[0]["LatestEndMicroseconds"]
            or mic["LatestEndMicroseconds"] <= playback[-1]["EarliestStartMicroseconds"]):
        raise ValueError("Microphone output did not span both playback changes.")


def select_alternate(active, original, requested):
    if len(set(original)) != 1 or original[0] not in active:
        raise ValueError("This fixture requires one common active render default.")
    if requested is None:
        if len(active) != 2:
            raise ValueError("Automatic selection requires two active outputs. Use --alternate-output for a named target.")
        return next(endpoint for endpoint in active if endpoint != original[0])

    matches = [endpoint for endpoint, name in active.items() if name == requested]
    if not requested.strip() or len(matches) != 1 or matches[0] == original[0]:
        raise ValueError("The alternate name must match exactly one active output other than the current default.")
    return matches[0]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--switch-playback", action="store_true")
    mode.add_argument("--check-report", type=Path, help="Check saved probe metadata without opening audio devices.")
    parser.add_argument("--alternate-output", metavar="NAME",
                        help="Select the alternate active render endpoint by exact Windows friendly name.")
    args = parser.parse_args()
    if args.check_report:
        if args.alternate_output is not None:
            parser.error("--alternate-output requires --switch-playback.")
        check_report(json.loads(args.check_report.read_text(encoding="utf-8-sig")))
        return

    from pycaw.constants import DEVICE_STATE, EDataFlow, ERole
    from pycaw.pycaw import AudioUtilities

    roles = (ERole.eConsole, ERole.eMultimedia, ERole.eCommunications)
    render, capture = EDataFlow.eRender, EDataFlow.eCapture
    enumerator = AudioUtilities.GetDeviceEnumerator()

    def defaults(flow):
        return tuple(enumerator.GetDefaultAudioEndpoint(flow.value, role.value).GetId()
                     for role in roles)

    original = defaults(render)
    microphones = defaults(capture)
    outputs = enumerator.EnumAudioEndpoints(render.value, DEVICE_STATE.ACTIVE.value)
    active = {}
    for i in range(outputs.GetCount()):
        output = outputs.Item(i)
        active[output.GetId()] = AudioUtilities.CreateDevice(output).FriendlyName if args.alternate_output is not None else None
    alternate = select_alternate(active, original, args.alternate_output)

    def report(label):
        ids = defaults(render)
        outputs_seen = "/".join("A" if i == original[0] else "B" if i == alternate else "?" for i in ids)
        mic_matches = defaults(capture) == microphones
        print(f"{datetime.now().astimezone().isoformat()} {label} render={outputs_seen} "
              f"original_mic_roles={mic_matches}", flush=True)
        return ids, mic_matches

    report("initial")
    # Invoke the same bounded probe used for manual runs. It generates synthetic
    # silence on the active output and writes only aggregate capture metadata.
    started = datetime.now().astimezone()
    probe = subprocess.Popen(["powershell", "-NoProfile", "-File", "tools/probe-audio-recovery.ps1",
                              "-NoBuild", "-Seconds", "20"])
    try:
        time.sleep(6)
        if probe.poll() is not None or defaults(render) != original or defaults(capture) != microphones:
            raise RuntimeError("The probe or default endpoints changed before the switch.")
        try:
            AudioUtilities.SetDefaultDevice(alternate, roles=[ERole.eMultimedia])
            current, mic_matches = report("switched")
            if current[1] != alternate or not mic_matches:
                raise RuntimeError("The alternate multimedia output was not confirmed.")
            time.sleep(6)
        finally:
            for role, target in zip(roles, original):
                if defaults(render)[role.value] != target:
                    AudioUtilities.SetDefaultDevice(target, roles=[role])
            if report("restored") != (original, True):
                raise RuntimeError("The original default roles were not restored.")
    finally:
        probe.wait(timeout=45)
    if probe.returncode:
        raise RuntimeError(f"The audio probe exited with code {probe.returncode}.")
    path = Path("artifacts/audio-recovery-probe/audio-recovery-probe.json")
    report_data = json.loads(path.read_text(encoding="utf-8-sig"))
    timestamp = datetime.fromisoformat(report_data["RecordedUtc"])
    if not started <= timestamp <= datetime.now().astimezone() or report_data["DurationSeconds"] != 20:
        raise RuntimeError("The probe report does not match this run.")
    check_report(report_data)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, RuntimeError) as error:
        raise SystemExit(str(error))
