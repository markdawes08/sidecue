"""Run a native monitor probe on a temporary Windows input desktop."""

import argparse
from contextlib import ExitStack
import ctypes as c
from ctypes import wintypes as w
import os
from pathlib import Path
import subprocess
import time
import uuid
import xml.etree.ElementTree as ET


class StartupInfo(c.Structure):
    _fields_ = [
        ("cb", w.DWORD), ("lpReserved", w.LPWSTR), ("lpDesktop", w.LPWSTR), ("lpTitle", w.LPWSTR),
        ("dwX", w.DWORD), ("dwY", w.DWORD), ("dwXSize", w.DWORD), ("dwYSize", w.DWORD),
        ("dwXCountChars", w.DWORD), ("dwYCountChars", w.DWORD), ("dwFillAttribute", w.DWORD),
        ("dwFlags", w.DWORD), ("wShowWindow", w.WORD), ("cbReserved2", w.WORD),
        ("lpReserved2", w.LPBYTE), ("hStdInput", w.HANDLE), ("hStdOutput", w.HANDLE), ("hStdError", w.HANDLE),
    ]


class ProcessInfo(c.Structure):
    _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("processId", w.DWORD), ("threadId", w.DWORD)]


def bind(dll, name, result, *arguments):
    function = getattr(dll, name)
    function.argtypes = arguments
    function.restype = result
    return function


user = c.WinDLL("user32", use_last_error=True)
kernel = c.WinDLL("kernel32", use_last_error=True)
security = c.WinDLL("advapi32", use_last_error=True)
open_input = bind(user, "OpenInputDesktop", w.HANDLE, w.DWORD, w.BOOL, w.DWORD)
create_desktop = bind(user, "CreateDesktopW", w.HANDLE, w.LPCWSTR, w.LPCWSTR, w.LPVOID, w.DWORD, w.DWORD, w.LPVOID)
get_info = bind(user, "GetUserObjectInformationW", w.BOOL, w.HANDLE, c.c_int, w.LPVOID, w.DWORD, w.LPDWORD)
switch_desktop = bind(user, "SwitchDesktop", w.BOOL, w.HANDLE)
close_desktop = bind(user, "CloseDesktop", w.BOOL, w.HANDLE)
close_handle = bind(kernel, "CloseHandle", w.BOOL, w.HANDLE)
create_job = bind(kernel, "CreateJobObjectW", w.HANDLE, w.LPVOID, w.LPCWSTR)
assign_job = bind(kernel, "AssignProcessToJobObject", w.BOOL, w.HANDLE, w.HANDLE)
terminate_job = bind(kernel, "TerminateJobObject", w.BOOL, w.HANDLE, w.UINT)
create_process = bind(kernel, "CreateProcessW", w.BOOL, w.LPCWSTR, w.LPWSTR, w.LPVOID, w.LPVOID, w.BOOL,
                      w.DWORD, w.LPVOID, w.LPCWSTR, c.POINTER(StartupInfo), c.POINTER(ProcessInfo))
resume = bind(kernel, "ResumeThread", w.DWORD, w.HANDLE)
terminate_process = bind(kernel, "TerminateProcess", w.BOOL, w.HANDLE, w.UINT)
wait_for = bind(kernel, "WaitForSingleObject", w.DWORD, w.HANDLE, w.DWORD)
get_exit_code = bind(kernel, "GetExitCodeProcess", w.BOOL, w.HANDLE, w.LPDWORD)
get_process = bind(kernel, "GetCurrentProcess", w.HANDLE)
open_token = bind(security, "OpenProcessToken", w.BOOL, w.HANDLE, w.DWORD, c.POINTER(w.HANDLE))
get_token_info = bind(security, "GetTokenInformation", w.BOOL, w.HANDLE, c.c_int, w.LPVOID, w.DWORD, w.LPDWORD)

READ_OBJECTS = 0x0001
CREATE_WINDOW = 0x0002
SWITCH_DESKTOP = 0x0100


def checked(result):
    if not result:
        raise c.WinError(c.get_last_error())
    return result


def desktop_name(handle):
    name = c.create_unicode_buffer(256)
    required = w.DWORD()
    checked(get_info(handle, 2, name, c.sizeof(name), c.byref(required)))  # UOI_NAME
    return name.value


def active_name():
    handle = checked(open_input(0, False, READ_OBJECTS))
    try:
        return desktop_name(handle)
    finally:
        close_desktop(handle)


def is_elevated():
    token = w.HANDLE()
    checked(open_token(get_process(), 0x0008, c.byref(token)))  # TOKEN_QUERY
    try:
        elevated, size = w.DWORD(), w.DWORD()
        checked(get_token_info(token, 20, c.byref(elevated), c.sizeof(elevated), c.byref(size)))  # TokenElevation
        return bool(elevated.value)
    finally:
        close_handle(token)


def run_tests(root, command, name):
    runtime = str(Path(command[0]).parent)
    environment = dict(os.environ, SIDECUE_MONITOR_PROBE_DESKTOP=name, DOTNET_ROOT=runtime, DOTNET_ROOT_X64=runtime,
                       DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")
    entries = sorted(environment.items(), key=lambda pair: pair[0].upper())
    block = c.create_unicode_buffer("\0".join(f"{key}={value}" for key, value in entries) + "\0")
    startup = StartupInfo(cb=c.sizeof(StartupInfo), lpDesktop="WinSta0\\" + name)
    process = ProcessInfo()
    with ExitStack() as handles:
        job = checked(create_job(None, None))
        handles.callback(close_handle, job)
        flags = subprocess.CREATE_NO_WINDOW | 0x0400 | 0x0004  # CREATE_UNICODE_ENVIRONMENT and CREATE_SUSPENDED
        arguments = c.create_unicode_buffer(subprocess.list2cmdline(command))
        checked(create_process(command[0], arguments, None, None, False, flags, block,
                               str(root), c.byref(startup), c.byref(process)))
        handles.callback(close_handle, process.process)
        handles.callback(close_handle, process.thread)
        try:
            checked(assign_job(job, process.process))
        except BaseException:
            checked(terminate_process(process.process, 1))
            raise
        try:
            if resume(process.thread) == 0xffffffff:
                raise c.WinError(c.get_last_error())
            deadline = time.monotonic() + 60
            while True:
                wait = wait_for(process.process, 200)
                if wait == 0xffffffff:
                    raise c.WinError(c.get_last_error())
                if active_name() != name:
                    raise RuntimeError("The synthetic desktop lost input ownership during the probe.")
                if wait == 0:
                    code = w.DWORD()
                    checked(get_exit_code(process.process, c.byref(code)))
                    return code.value
                if time.monotonic() >= deadline:
                    raise TimeoutError("The monitor probe exceeded its 60-second deadline.")
        finally:
            # The suspended launch places dotnet and its testhost descendants in our job.
            checked(terminate_job(job, 1))
            wait_for(process.process, 3000)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", action="store_true", required=True, help="temporarily activate the synthetic desktop")
    parser.add_argument("--case", choices=("overlay", "equal-resolution"), default="overlay")
    args = parser.parse_args()
    elevated = is_elevated()
    print(f"Launcher token elevated={elevated}", flush=True)
    root = Path(__file__).resolve().parents[3]
    dotnet = root / "artifacts/dotnet/dotnet.exe"
    if not dotnet.is_file():
        raise RuntimeError("The repository's pinned .NET SDK is required.")
    results = root / "artifacts/test-results"
    if args.case == "equal-resolution":
        if elevated:
            raise RuntimeError("Run the equal-resolution check from an ordinary interactive session.")
        test = "EqualResolutionMonitorPreviewTests.EachSelectedMonitorShowsItsOwnPreview"
        report = results / f"sc-005j-{uuid.uuid4().hex}.trx"
    else:
        test = "OverlayMonitorCaptureProbeTests.WholeMonitorCaptureOfOverlayAndDetails"
        report = results / "sc-002m-monitor.trx"
    test = "Sidecue.Desktop.Tests." + test
    before = report.stat().st_mtime_ns if report.exists() else None
    command = [str(dotnet), "test", "tests/Sidecue.Desktop.Tests", "-c", "Release", "--no-build", "--no-restore",
               "--filter", f"FullyQualifiedName={test}", "--logger",
               f"trx;LogFileName={report.name}", "--results-directory", str(results)]
    name = "SidecueMonitorProbe-" + uuid.uuid4().hex
    with ExitStack() as handles:
        original = checked(open_input(0, False, READ_OBJECTS | SWITCH_DESKTOP))
        handles.callback(close_desktop, original)
        if desktop_name(original).casefold() != "default":
            raise RuntimeError("The interactive default desktop must be active before the probe.")
        isolated = checked(create_desktop(name, None, None, 0, READ_OBJECTS | CREATE_WINDOW | SWITCH_DESKTOP, None))
        handles.callback(close_desktop, isolated)
        if active_name().casefold() != "default":
            raise RuntimeError("The input desktop changed before the probe started.")
        try:
            checked(switch_desktop(isolated))
            if active_name() != name:
                raise RuntimeError("The synthetic desktop did not become active.")
            print("Synthetic desktop active.", flush=True)
            code = run_tests(root, command, name)
        finally:
            # If the user or Windows switched away, respect the new input desktop.
            if active_name() == name:
                checked(switch_desktop(original))
            if active_name().casefold() != "default":
                raise RuntimeError("Input moved to another desktop. The launcher left it active.")
            print("Original desktop active.", flush=True)
    if code:
        return code
    if not report.is_file() or report.stat().st_mtime_ns == before:
        raise RuntimeError("The monitor probe did not write a fresh TRX result.")
    outcomes = ET.parse(report).findall(".//{*}UnitTestResult")
    if (len(outcomes) != 1 or outcomes[0].get("outcome") != "Passed"
            or outcomes[0].get("testName") != test):
        raise RuntimeError("The expected native monitor test did not pass.")
    print(f"Monitor probe passed. Results in artifacts/test-results/{report.name}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
