"""Check playback or microphone recovery during a Windows default-device switch."""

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
        if number > final_epoch:
            raise ValueError(f"{stream} was unexpected for this switch.")
        if [event.get("Stage") for event in records] != ["Opened", "StopRequested", "StopCompleted", "Disposed"]:
            raise ValueError(f"{stream} lacks an ordered open, stop request, stop completion and disposal.")
        _, requested, completed, disposed = records
        reasons = ("End",) if number == final_epoch else ("Recovery", "Pause")
        reason = requested.get("Reason")
        if reason not in reasons or completed.get("Reason") != reason:
            raise ValueError(f"{stream} did not complete the expected stop ({' or '.join(reasons)}).")

        # An endpoint switched away from can already be unavailable when released.
        allowed = [("Stopped", None)]
        if number != final_epoch:
            allowed.append(("Failed", "DeviceUnavailable"))
        for event in (completed, disposed):
            terminal = (event.get("RawTerminalState"), event.get("RawTerminalError", "Missing"))
            if terminal not in allowed:
                raise ValueError(f"{stream} recorded {terminal} at {event['Stage']}.")


def check_report(report, switched_source="Loopback"):
    labels = {"Microphone": "Microphone", "Loopback": "RemotePlayback"}
    if switched_source not in labels:
        raise ValueError("The switched source must be Microphone or Loopback.")
    if report.get("FailureType") is not None:
        raise ValueError("The capture probe reported a failure.")
    producing = {}
    for name, label in labels.items():
        source = report[name]
        if (source["Source"] != label or not source["ValidIdentity"] or not source["ValidTimeline"]
                or source["OmittedEpochEvents"] or source["TerminalState"] != "Stopped" or source["TerminalError"]):
            raise ValueError(f"{name} failed source checks (terminal {source['TerminalState']}, {source['TerminalError']}).")
        epochs = [epoch for epoch in source["Epochs"] if epoch["Frames"] > 0]
        producing[name] = epochs
        # A bounded reopen attempt can end before the first frame arrives.
        if name != switched_source and [epoch["EpochNumber"] for epoch in source["Epochs"]] != [0]:
            raise ValueError(f"{name} did not record the expected epochs.")
        if len(epochs) != (3 if name == switched_source else 1):
            raise ValueError(f"{name} did not record the expected epochs.")
        for epoch in epochs:
            if (not epoch["ValidFormat"] or not epoch["OrderedSequences"] or epoch["Failures"]
                    or epoch["EarliestStartMicroseconds"] >= epoch["LatestEndMicroseconds"]):
                raise ValueError(f"{name} had missing, invalid or failed output.")
        for outgoing, incoming in zip(epochs, epochs[1:]):
            if (incoming["EpochNumber"] <= outgoing["EpochNumber"]
                    or outgoing["Gaps"].get("DeviceUnavailable:Unknown", {}).get("Count", 0) < 1
                    or incoming["EarliestStartMicroseconds"] < outgoing["LatestEndMicroseconds"]):
                raise ValueError(f"{name} did not record the expected gap between epochs.")
        check_raw_lifetimes(name, source, epochs[-1]["EpochNumber"])
    stationary_source = "Microphone" if switched_source == "Loopback" else "Loopback"
    stable = producing[stationary_source][0]
    switched = producing[switched_source]
    if (stable["EarliestStartMicroseconds"] >= switched[0]["LatestEndMicroseconds"]
            or stable["LatestEndMicroseconds"] <= switched[-1]["EarliestStartMicroseconds"]):
        raise ValueError(f"{stationary_source} output did not span both {switched_source} changes.")


def select_alternate(active, original, requested):
    if len(set(original)) != 1 or original[0] not in active:
        raise ValueError("This fixture requires one common active default for the selected flow.")
    if requested is None:
        if len(active) != 2:
            raise ValueError("Automatic selection requires two active endpoints in the selected flow. Supply the alternate name.")
        return next(endpoint for endpoint in active if endpoint != original[0])

    matches = [endpoint for endpoint, name in active.items() if name == requested]
    if not requested.strip() or len(matches) != 1 or matches[0] == original[0]:
        raise ValueError("The alternate name must match exactly one active endpoint other than the current default.")
    return matches[0]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--switch-playback", action="store_true")
    mode.add_argument("--switch-microphone", action="store_true")
    mode.add_argument("--check-report", type=Path, help="Check saved playback-switch metadata offline.")
    mode.add_argument("--check-microphone-report", type=Path, help="Check saved microphone-switch metadata offline.")
    parser.add_argument("--alternate-output", metavar="NAME",
                        help="Select the alternate active render endpoint by exact Windows friendly name.")
    parser.add_argument("--alternate-input", metavar="NAME",
                        help="Select the alternate active microphone by exact Windows friendly name.")
    args = parser.parse_args()
    if args.alternate_output is not None and not args.switch_playback:
        parser.error("--alternate-output requires --switch-playback.")
    if args.alternate_input is not None and not args.switch_microphone:
        parser.error("--alternate-input requires --switch-microphone.")
    switched_source = "Microphone" if args.switch_microphone or args.check_microphone_report else "Loopback"
    report_path = args.check_microphone_report or args.check_report
    if report_path:
        check_report(json.loads(report_path.read_text(encoding="utf-8-sig")), switched_source)
        return

    from pycaw.constants import DEVICE_STATE, EDataFlow, ERole
    from pycaw.pycaw import AudioUtilities

    roles = (ERole.eConsole, ERole.eMultimedia, ERole.eCommunications)
    if args.switch_microphone:
        switched, stationary = EDataFlow.eCapture, EDataFlow.eRender
        flow_label, stationary_label, requested = "capture", "render", args.alternate_input
    else:
        switched, stationary = EDataFlow.eRender, EDataFlow.eCapture
        flow_label, stationary_label, requested = "render", "mic", args.alternate_output
    enumerator = AudioUtilities.GetDeviceEnumerator()

    def defaults(flow):
        return tuple(enumerator.GetDefaultAudioEndpoint(flow.value, role.value).GetId()
                     for role in roles)

    original = defaults(switched)
    other_original = defaults(stationary)
    endpoints = enumerator.EnumAudioEndpoints(switched.value, DEVICE_STATE.ACTIVE.value)
    active = {}
    for i in range(endpoints.GetCount()):
        endpoint = endpoints.Item(i)
        active[endpoint.GetId()] = AudioUtilities.CreateDevice(endpoint).FriendlyName if requested is not None else None
    alternate = select_alternate(active, original, requested)

    def report(label):
        ids = defaults(switched)
        aliases = "/".join("A" if i == original[0] else "B" if i == alternate else "?" for i in ids)
        other_matches = defaults(stationary) == other_original
        print(f"{datetime.now().astimezone().isoformat()} {label} {flow_label}={aliases} "
              f"original_{stationary_label}_roles={other_matches}", flush=True)
        return ids, other_matches

    report("initial")
    # Invoke the same bounded probe used for manual runs. It generates synthetic
    # silence on the active output and writes only aggregate capture metadata.
    started = datetime.now().astimezone()
    probe = subprocess.Popen(["powershell", "-NoProfile", "-File", "tools/probe-audio-recovery.ps1",
                              "-NoBuild", "-Seconds", "20"])
    try:
        time.sleep(6)
        if probe.poll() is not None or defaults(switched) != original or defaults(stationary) != other_original:
            raise RuntimeError("The probe or default endpoints changed before the switch.")
        try:
            AudioUtilities.SetDefaultDevice(alternate, roles=[ERole.eMultimedia])
            current, other_matches = report("switched")
            if current[1] != alternate or not other_matches:
                raise RuntimeError("The requested Multimedia switch was not confirmed with the other flow unchanged.")
            time.sleep(6)
        finally:
            for role, target in zip(roles, original):
                if defaults(switched)[role.value] != target:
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
    check_report(report_data, switched_source)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, RuntimeError) as error:
        raise SystemExit(str(error))
