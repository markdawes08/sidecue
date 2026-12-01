"""Offline SC-003H regression checks using synthetic probe metadata."""

from pathlib import Path
import runpy
import unittest


driver = Path(__file__).resolve().parents[1] / "SC-003F" / "switch-playback.py"
fixture = runpy.run_path(str(driver))
check_report = fixture["check_report"]
select_alternate = fixture["select_alternate"]


def source(label, spans):
    epochs = []
    events = []
    for number, (start, end, has_frames) in enumerate(spans):
        reason = "End" if number == len(spans) - 1 else "Recovery"
        epochs.append({
            "EpochNumber": number,
            "Frames": 5 if has_frames else 0,
            "ValidFormat": True,
            "OrderedSequences": True,
            "Failures": 0,
            "EarliestStartMicroseconds": start if has_frames else None,
            "LatestEndMicroseconds": end if has_frames else None,
            "Gaps": {"DeviceUnavailable:Unknown": {"Count": 1}} if reason == "Recovery" else {},
        })
        for stage, offset, stop_reason, state in (
            ("Opened", start - 1, None, None),
            ("StopRequested", end, reason, None),
            ("StopCompleted", end + 1, reason, "Stopped"),
            ("Disposed", end + 2, None, "Stopped"),
        ):
            events.append({"Epoch": number, "OffsetMicroseconds": offset, "Stage": stage,
                           "Reason": stop_reason, "RawTerminalState": state, "RawTerminalError": None})
    return {"Source": label, "ValidIdentity": True, "ValidTimeline": True, "OmittedEpochEvents": 0,
            "TerminalState": "Stopped", "TerminalError": None, "Epochs": epochs, "RawLifetime": events}


def synthetic_report(switched_source="Loopback"):
    steady = [(100_000, 9_000_000, True)]
    changing = [
        (200_000, 2_000_000, True), (2_100_000, 2_400_000, False),
        (3_000_000, 5_000_000, True), (6_000_000, 8_500_000, True),
    ]
    return {
        "FailureType": None,
        "Microphone": source("Microphone", changing if switched_source == "Microphone" else steady),
        "Loopback": source("RemotePlayback", changing if switched_source == "Loopback" else steady),
    }


class OutputSelectionTests(unittest.TestCase):
    def test_automatic_pair_and_explicit_alternate(self):
        original = ("a", "a", "a")
        self.assertEqual(select_alternate({"a": None, "b": None}, original, None), "b")
        active = {"a": "Headphones", "b": "Display", "c": "Speakers"}
        self.assertEqual(select_alternate(active, original, "Display"), "b")
        for requested in (None, "Headphones", "Disconnected", "display"):
            with self.subTest(requested=requested), self.assertRaises(ValueError):
                select_alternate(active, original, requested)
        with self.assertRaises(ValueError):
            select_alternate({**active, "c": "Display"}, original, "Display")


class SwitchReportTests(unittest.TestCase):
    def test_microphone_switch_requires_transition_gaps_and_stationary_playback(self):
        report = synthetic_report("Microphone")
        check_report(report, "Microphone")
        with self.assertRaises(ValueError):
            check_report(report, "Unknown")
        report["Microphone"]["Epochs"][2]["Gaps"].clear()
        with self.assertRaises(ValueError):
            check_report(report, "Microphone")

        report = synthetic_report("Microphone")
        report["Loopback"] = synthetic_report()["Loopback"]
        with self.assertRaises(ValueError):
            check_report(report, "Microphone")

    def test_released_streams_pass_including_frame_free_recovery(self):
        report = synthetic_report()
        for event in report["Loopback"]["RawLifetime"]:
            if event["Epoch"] != 0 or event["Stage"] == "Opened":
                continue
            if event["Stage"] in ("StopRequested", "StopCompleted"):
                event["Reason"] = "Pause"
            event["RawTerminalState"] = "Failed"
            event["RawTerminalError"] = "DeviceUnavailable"
        check_report(report)

    def test_aggregate_stopped_cannot_replace_raw_stop_or_disposal(self):
        for stage in ("StopCompleted", "Disposed"):
            with self.subTest(stage=stage):
                report = synthetic_report()
                mic = report["Microphone"]
                mic["RawLifetime"] = [event for event in mic["RawLifetime"] if event["Stage"] != stage]
                with self.assertRaises(ValueError):
                    check_report(report)

    def test_legacy_report_without_lifetime_is_insufficient(self):
        report = synthetic_report()
        del report["Loopback"]["RawLifetime"]
        with self.assertRaises(ValueError):
            check_report(report)

    def test_every_producing_epoch_needs_a_lifetime(self):
        report = synthetic_report()
        playback = report["Loopback"]
        playback["RawLifetime"] = [event for event in playback["RawLifetime"] if event["Epoch"] != 2]
        with self.assertRaises(ValueError):
            check_report(report)

    def test_even_frame_free_open_must_be_released(self):
        report = synthetic_report()
        playback = report["Loopback"]
        playback["RawLifetime"] = [event for event in playback["RawLifetime"]
                                   if event["Epoch"] != 1 or event["Stage"] == "Opened"]
        with self.assertRaises(ValueError):
            check_report(report)

    def test_final_stream_must_complete_end_successfully(self):
        for reason, state, error in (("Recovery", "Stopped", None), ("End", "Failed", "DeviceUnavailable")):
            with self.subTest(reason=reason, state=state):
                report = synthetic_report()
                for event in report["Loopback"]["RawLifetime"]:
                    if event["Epoch"] == 3:
                        if event["Stage"] in ("StopRequested", "StopCompleted"):
                            event["Reason"] = reason
                        if event["Stage"] in ("StopCompleted", "Disposed"):
                            event["RawTerminalState"] = state
                            event["RawTerminalError"] = error
                with self.assertRaises(ValueError):
                    check_report(report)


if __name__ == "__main__":
    unittest.main()
